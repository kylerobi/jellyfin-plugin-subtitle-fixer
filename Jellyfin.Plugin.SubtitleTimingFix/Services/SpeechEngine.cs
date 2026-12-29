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
    private static volatile bool _expectGpu;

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

    /// <summary>What is being done now: voices (find where people talk, always on the processor), gpu or cpu (recognize words there), or null.</summary>
    public static string? Doing { get; set; }

    /// <summary>Gets a value indicating whether the engine was loaded with Vulkan, so a graphics card can be used.</summary>
    public static bool GpuFound { get; private set; }

    /// <summary>Gets a value indicating whether this start of Jellyfin already looked for a graphics card and found none it can use.</summary>
    public static bool NoGpu => _loaded && !GpuFound;

    /// <summary>Gets a value indicating whether this computer can run the speech engine that comes with the plugin.</summary>
    public static bool Supported => OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    /// <summary>When someone speaks, in seconds from the start of the samples.</summary>
    public IReadOnlyList<Speech> FindSpeech(float[] samples)
    {
        Doing = "voices";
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

        _expectGpu = _useGpu;
        Doing = _useGpu && GpuFound ? "gpu" : "cpu";
        _words ??= WhisperFactory.FromPath(
            _modelPath ?? throw new InvalidOperationException("No speech model."),
            new WhisperFactoryOptions { UseGpu = _useGpu, UseDtwTimeStamps = true, HeadsPreset = _heads });

        var words = new List<HeardWord>();
        var processor = _words.CreateBuilder()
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
            }
        }

        return words;
    }

    public void Dispose()
    {
        _expectGpu = false;
        _detector.Dispose();
        _voice.Dispose();
        _words?.Dispose();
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

            // A Vulkan loader without a working driver only shows when a model is loaded for the graphics card; whisper.cpp
            // then uses the processor. It says the same when the graphics card wasn't asked for.
            LogProvider.AddLogger((_, message) =>
            {
                if (message?.Contains("no GPU found", StringComparison.Ordinal) == true && _expectGpu)
                {
                    GpuFound = false;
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
