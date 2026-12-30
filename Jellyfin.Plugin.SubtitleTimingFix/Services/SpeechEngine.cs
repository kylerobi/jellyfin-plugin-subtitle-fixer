using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using Jellyfin.Plugin.SubtitleTimingFix.Timing;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>A stretch of the audio in which someone speaks. Times are in seconds.</summary>
public readonly record struct Speech(double Start, double End);

/// <summary>
/// Listens to audio with whisper.cpp. The voice detector is part of the plugin and always runs on the processor, where it is
/// already fast. Turning speech into text uses a model downloaded by <see cref="ModelStore"/>, on the processor or, through
/// Vulkan, on an Intel, NVIDIA or AMD graphics card.
/// </summary>
public sealed class SpeechEngine : IDisposable
{
    public const int SampleRate = 16000;

    private static readonly Lock LoadLock = new();
    private static bool _loaded;

    /// <summary>
    /// One at a time on the graphics card: together they aren't faster, and each needs memory there. Live Subtitles takes
    /// turns with the same one. Each plugin has its own copy of this class, so it's kept where both can find it.
    /// </summary>
    private static readonly SemaphoreSlim GpuLane = SharedLane();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<SpeechEngine, string> Busy = new();
    private static volatile bool _sawGpu;

    private readonly int _threads;
    private readonly bool _useGpu;
    private readonly WhisperVadFactory _voice;
    private readonly WhisperVadProcessor _detector;
    private readonly string? _modelPath;
    private readonly WhisperAlignmentHeadsPreset _heads;
    private WhisperFactory? _words;

    /// <param name="voiceModelPath">The voice detector's file.</param>
    /// <param name="modelPath">The speech-to-text model's file, or null to only detect voices.</param>
    /// <param name="heads">Which model that is, for exact word times.</param>
    /// <param name="threads">How many processor threads to use.</param>
    /// <param name="useGpu">Turn speech into text on the graphics card. Ignored when <see cref="GpuFound"/> is false.</param>
    /// <param name="libraryFolder">The folder that holds "runtimes".</param>
    public SpeechEngine(string voiceModelPath, string? modelPath, WhisperAlignmentHeadsPreset heads, int threads, bool useGpu, string libraryFolder)
    {
        Load(voiceModelPath, libraryFolder);
        _threads = threads;
        _useGpu = useGpu && GpuFound;
        _modelPath = modelPath;
        _heads = heads;
        _voice = WhisperVadFactory.FromPath(voiceModelPath, new WhisperFactoryOptions { UseGpu = false });
        _detector = _voice.CreateBuilder()
            .WithThreads(1) // so small that sharing the work only slows it down
            .WithUseGpu(false)
            .WithThreshold(0.5f)
            .WithMinSpeechDuration(TimeSpan.FromMilliseconds(120))
            .WithMinSilenceDuration(TimeSpan.FromMilliseconds(120))
            .WithSpeechPadding(TimeSpan.Zero)
            .Build();
    }

    /// <summary>Gets a value indicating whether speech can be turned into text.</summary>
    public bool CanRead => _modelPath is not null;

    /// <summary>Gets or sets a value indicating whether graphics drivers may be loaded at all. Only counts before the first use.</summary>
    public static bool AllowGpu { get; set; } = true;

    /// <summary>Gets what is being done now: gpu or cpu (recognize words there), voices (find where people talk, always on the processor), or null.</summary>
    public static string? Doing
    {
        get
        {
            var all = Busy.Values.ToHashSet();
            return all.Contains("gpu") ? "gpu" : all.Contains("cpu") ? "cpu" : all.Contains("voices") ? "voices" : null;
        }
    }

    /// <summary>Gets or sets what to call when the graphics card is about to be used (true) and when that's over (false).</summary>
    public static Action<bool>? GpuInUse { get; set; }

    /// <summary>Gets or sets what to call when the graphics card did its work without a problem.</summary>
    public static Action? GpuWorked { get; set; }

    /// <summary>Gets a value indicating whether the engine's libraries are loaded, graphics drivers included.</summary>
    public static bool Loaded => _loaded;

    /// <summary>Gets a value indicating whether the engine was loaded with Vulkan, so a graphics card can be used.</summary>
    public static bool GpuFound { get; private set; }

    /// <summary>Gets a value indicating whether this start of Jellyfin already looked for a graphics card and found none it can use.</summary>
    public static bool NoGpu => _loaded && !GpuFound;

    /// <summary>Gets a value indicating whether the graphics drivers weren't allowed to be loaded, so only a restart can bring the card back.</summary>
    public static bool Skipped => _loaded && !AllowGpu;

    /// <summary>Gets a value indicating whether this computer can run the speech engine that comes with the plugin.</summary>
    public static bool Supported => OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    /// <summary>Gets the two-letter code of the language of the last words, when it was asked to find that out ("auto").</summary>
    public string? Language { get; private set; }

    /// <summary>When someone speaks, in seconds from the start of the samples.</summary>
    public IReadOnlyList<Speech> FindSpeech(float[] samples)
    {
        Busy[this] = "voices";
        return _detector.DetectSpeech(samples).Select(s => new Speech(s.Start.TotalSeconds, s.End.TotalSeconds)).ToList();
    }

    /// <summary>What is said, with the time of every word in seconds from the start of the samples.</summary>
    /// <param name="samples">At most 30 seconds of audio.</param>
    /// <param name="language">Two-letter language code, or "auto".</param>
    /// <param name="cancellationToken">Stops listening.</param>
    public async Task<IReadOnlyList<HeardWord>> ReadAsync(ReadOnlyMemory<float> samples, string language, CancellationToken cancellationToken)
    {
        if (samples.Length < SampleRate)
        {
            return []; // too short for whisper.cpp to time words in, see below
        }

        return await TakeTurnAsync(() => RecognizeAsync(samples, language, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The two-letter code of the language that is spoken, or null when it isn't known.</summary>
    /// <param name="samples">At most 30 seconds of audio.</param>
    /// <param name="cancellationToken">Stops waiting for the graphics card.</param>
    public Task<string?> LanguageAsync(float[] samples, CancellationToken cancellationToken)
        => TakeTurnAsync(
            async () =>
            {
                var processor = Words().CreateBuilder().WithThreads(_threads).Build();
                await using (processor.ConfigureAwait(false))
                {
                    return processor.DetectLanguage(samples);
                }
            },
            cancellationToken);

    /// <summary>Only one at a time uses the graphics card.</summary>
    private async Task<T> TakeTurnAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        if (!_useGpu)
        {
            Busy[this] = "cpu";
            return await work().ConfigureAwait(false);
        }

        await GpuLane.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Busy[this] = GpuFound ? "gpu" : "cpu";
            _sawGpu = _words is not null && GpuFound; // it's only said when the model is loaded
            GpuInUse?.Invoke(true);
            var result = await work().ConfigureAwait(false);

            // A Vulkan loader without a working driver only shows here: whisper.cpp then uses the processor.
            GpuFound = _sawGpu;
            if (GpuFound)
            {
                GpuWorked?.Invoke();
            }

            return result;
        }
        finally
        {
            GpuInUse?.Invoke(false);
            GpuLane.Release();
        }
    }

    private WhisperFactory Words() => _words ??= WhisperFactory.FromPath(
        _modelPath ?? throw new InvalidOperationException("No speech model."),
        new WhisperFactoryOptions { UseGpu = _useGpu, UseDtwTimeStamps = true, HeadsPreset = _heads });

    private async Task<IReadOnlyList<HeardWord>> RecognizeAsync(ReadOnlyMemory<float> samples, string language, CancellationToken cancellationToken)
    {
        var words = new List<HeardWord>();
        Language = null;
        var processor = Words().CreateBuilder()
            .WithLanguage(WhisperFactory.GetSupportedLanguages().Contains(language) ? language : "auto")
            .WithThreads(_threads)
            .WithNoContext()
            .WithTokenTimestamps()
            // whisper.cpp ends the whole process (so Jellyfin) when it times words in less than 0.16 s of audio, and it cuts the
            // clip there when the first sentence it hears seems to be that short. As a single segment it always times the
            // whole clip. The limit on words makes sure that a clip on which it keeps repeating itself ends the same way.
            .WithSingleSegment()
            .WithMaxTokensPerSegment(200)
            .WithTemperatureInc(0) // no second tries: another place in the audio is a better use of the time
            .Build();
        await using (processor.ConfigureAwait(false))
        {
            await foreach (var segment in processor.ProcessAsync(samples, cancellationToken).ConfigureAwait(false))
            {
                AddWords(segment, words);
                Language = segment.Language is { Length: > 0 } heard ? heard : null;
            }
        }

        return words;
    }

    public void Dispose()
    {
        Busy.TryRemove(this, out _);
        _detector.Dispose();
        _voice.Dispose();
        if (!_useGpu || _words is null)
        {
            _words?.Dispose();
            return;
        }

        GpuLane.Wait();
        try
        {
            GpuInUse?.Invoke(true);
            _words.Dispose();
        }
        finally
        {
            GpuInUse?.Invoke(false);
            GpuLane.Release();
        }
    }

    private static void AddWords(SegmentData segment, List<HeardWord> words)
    {
        var tokens = segment.Tokens.Where(t => t.Text is { Length: > 0 } text && !text.StartsWith("[_", StringComparison.Ordinal) && !text.StartsWith("<|", StringComparison.Ordinal)).ToList();
        if (tokens.Count == 0)
        {
            return;
        }

        // Whisper reports words slightly after they start: 0.15 s, measured on films with well-timed subtitles.
        static double Time(WhisperToken t) => ((t.DtwTimestamp >= 0 ? t.DtwTimestamp : t.Start) / 100.0) - 0.15;

        if (segment.Text.Any(TextMatcher.WithoutSpaces))
        {
            // Tokens can hold part of a character here, so spread the text over them instead.
            var characters = TextMatcher.Words(segment.Text).ToList();
            for (var i = 0; i < characters.Count; i++)
            {
                words.Add(new HeardWord(characters[i], Time(tokens[(int)((long)i * tokens.Count / characters.Count)])));
            }

            return;
        }

        var word = new StringBuilder();
        double start = 0;
        void Flush()
        {
            foreach (var w in TextMatcher.Words(word.ToString()))
            {
                words.Add(new HeardWord(w, start));
            }

            word.Clear();
        }

        foreach (var token in tokens)
        {
            if (word.Length == 0 || token.Text![0] == ' ')
            {
                Flush();
                start = Time(token);
            }

            word.Append(token.Text);
        }

        Flush();
    }

    private static SemaphoreSlim SharedLane()
    {
        const string Name = "KyleRobi.SpeechGpuLane"; // the same in Live Subtitles
        lock (AppDomain.CurrentDomain)
        {
            if (AppDomain.CurrentDomain.GetData(Name) is not SemaphoreSlim lane)
            {
                lane = new SemaphoreSlim(1, 1);
                AppDomain.CurrentDomain.SetData(Name, lane);
            }

            return lane;
        }
    }

    private static void Load(string voiceModelPath, string libraryFolder)
    {
        lock (LoadLock)
        {
            if (_loaded)
            {
                return;
            }

            if (!Supported)
            {
                throw new PlatformNotSupportedException("The speech engine only runs on Linux (x64 or arm64).");
            }

            // whisper.cpp needs OpenMP, which Jellyfin's Docker image doesn't have.
            if (!NativeLibrary.TryLoad("libgomp.so.1", out _))
            {
                var architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
                NativeLibrary.Load(Path.Combine(libraryFolder, "runtimes", architecture, "libgomp.so.1"));
            }

            var vulkan = CanUseVulkan();
            string? links = null;
            if (vulkan && !(Avx2.IsSupported && Fma.IsSupported))
            {
                try
                {
                    links = WithoutAvx2(libraryFolder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    vulkan = false;
                }
            }

            RuntimeOptions.LibraryPath = Path.Combine(links ?? libraryFolder, "any");
            RuntimeOptions.RuntimeLibraryOrder = vulkan
                ? [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx]
                : [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];

            // Loading happens with the first model, so load the small one that comes with the plugin.
            using (WhisperVadFactory.FromPath(voiceModelPath, new WhisperFactoryOptions { UseGpu = false }))
            {
                GpuFound = RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan;
            }

            if (links is not null)
            {
                Directory.Delete(links, true); // not needed once loaded; this leaves the files themselves alone
            }

            // whisper.cpp only says this when it was asked to use the graphics card, which happens one at a time.
            LogProvider.AddLogger((_, message) =>
            {
                if (message?.Contains("whisper_backend_init_gpu: using ", StringComparison.Ordinal) == true)
                {
                    _sawGpu = true;
                }
            });
            _loaded = true;
        }
    }

    /// <summary>
    /// The build for graphics cards comes with processor code that needs AVX2, which virtual machines often hide. Only that one
    /// file does, and the build for old processors has the same file without it. So this puts links to the right files in a
    /// temporary folder, laid out the way Whisper.net looks for them.
    /// </summary>
    private static string WithoutAvx2(string libraryFolder)
    {
        var from = Path.Combine(libraryFolder, "runtimes");
        var root = Directory.CreateTempSubdirectory("subtitle-timing-fix-").FullName;
        var vulkan = Directory.CreateDirectory(Path.Combine(root, "runtimes", "vulkan", "linux-x64")).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(from, "vulkan", "linux-x64")))
        {
            var name = Path.GetFileName(file);
            File.CreateSymbolicLink(Path.Combine(vulkan, name), name.StartsWith("libggml-cpu", StringComparison.Ordinal) ? Path.Combine(from, "noavx", "linux-x64", name) : file);
        }

        // For when the graphics card's build can't be loaded.
        Directory.CreateSymbolicLink(Path.Combine(root, "runtimes", "noavx"), Path.Combine(from, "noavx"));
        return root;
    }

    /// <summary>
    /// Whether there's a graphics card and a Vulkan loader. Jellyfin's ffmpeg package has a loader with the Intel and AMD
    /// drivers; NVIDIA's driver comes from the host.
    /// </summary>
    private static bool CanUseVulkan()
    {
        if (!AllowGpu || RuntimeInformation.ProcessArchitecture != Architecture.X64
            || !(File.Exists("/dev/nvidiactl") || (Directory.Exists("/dev/dri") && Directory.EnumerateFiles("/dev/dri", "renderD*").Any())
                || Environment.GetEnvironmentVariable("SUBTITLETIMINGFIX_TEST_VULKAN") == "1"))
        {
            return false;
        }

        return NativeLibrary.TryLoad("libvulkan.so.1", out _) || NativeLibrary.TryLoad("/usr/lib/jellyfin-ffmpeg/lib/libvulkan.so.1", out _);
    }
}
