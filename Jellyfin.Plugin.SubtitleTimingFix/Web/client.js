/*
 * Subtitle Timing Fix: lets people ask for subtitles to be moved to the right time.
 * The option is in Jellyfin Enhanced's "Report an issue" window, under Subtitles. Where that window isn't offered, it's in
 * the menu (⋮) of the episode or movie. The video player's subtitle menu has it too, and shows the moved subtitles right away.
 */
(function () {
    'use strict';
    if (window.__subtitleTimingFix) return;
    window.__subtitleTimingFix = true;

    var lastItem = null; // the card or page whose menu was opened last

    function api() { return window.ApiClient; }

    function call(type, path, body) {
        var options = { type: type, url: api().getUrl('SubtitleTimingFix/' + path), dataType: 'json' };
        if (body) {
            options.data = JSON.stringify(body);
            options.contentType = 'application/json';
        }
        return api().ajax(options);
    }

    function el(tag, className, text) {
        var e = document.createElement(tag);
        if (className) e.className = className;
        if (text) e.textContent = text;
        return e;
    }

    function pageItemId() {
        var query = (window.location.hash.split('?')[1] || '');
        return /details/.test(window.location.hash) ? new URLSearchParams(query).get('id') : null;
    }

    function addStyle() {
        if (document.getElementById('stf-style')) return;
        var style = el('style');
        style.id = 'stf-style';
        style.textContent = [
            '.stf-panel{display:flex;flex-direction:column;gap:.7em;margin:.4em 0 1em}',
            '.stf-panel p{margin:0;line-height:1.4}',
            '.stf-panel label{display:block;margin-bottom:.3em}',
            '.stf-panel select{width:100%;box-sizing:border-box;padding:.6em .7em;border-radius:.5em;border:1px solid rgba(255,255,255,.2);background:rgba(0,0,0,.35);color:inherit;font:inherit}',
            '.stf-panel select option{color:#fff;background:#222}',
            '.stf-buttons{display:flex;flex-wrap:wrap;gap:.6em}',
            '.stf-buttons button{margin:0}',
            '.stf-status{display:flex;align-items:center;gap:.6em;min-height:1.4em}',
            '.stf-status:empty{display:none}',
            '.stf-spin{flex:none;width:1em;height:1em;border:.18em solid currentColor;border-right-color:transparent;border-radius:50%;animation:stf-spin 1s linear infinite}',
            '@keyframes stf-spin{to{transform:rotate(360deg)}}',
            '.stf-back{position:fixed;inset:0;z-index:1200;display:flex;align-items:center;justify-content:center;padding:1em;background:rgba(0,0,0,.65)}',
            '.stf-dialog{width:100%;max-width:30em;max-height:90vh;overflow:auto;box-sizing:border-box;padding:1.4em;border-radius:1em;background:#202020;color:#fff}',
            '.stf-dialog h2{margin:0 0 .6em}',
            '.stf-note{position:fixed;z-index:1200;top:max(4.6em,calc(env(safe-area-inset-top) + 4.6em));left:50%;transform:translateX(-50%);box-sizing:border-box;width:max-content;max-width:min(34em,calc(100vw - 2em));display:flex;align-items:center;gap:.9em;padding:.7em 1.1em;border-radius:1em;background:rgba(20,20,20,.88);color:#fff;line-height:1.35}',
            '.stf-note button{flex:none;margin:0;padding:.45em .9em;border:0;border-radius:.6em;background:rgba(255,255,255,.18);color:inherit;font:inherit;cursor:pointer}',
            '.stf-note button:hover,.stf-note button:focus-visible{background:rgba(255,255,255,.32)}',
            '.stf-note [hidden]{display:none}'
        ].join('\n');
        document.head.appendChild(style);
    }

    // The controls themselves, used in the report window and in the plugin's own window.
    // getItem returns a promise of an item id, or of null when none is chosen yet.
    function panel(getItem, buttonClass) {
        addStyle();
        var root = el('div', 'stf-panel');
        var intro = el('p', '', 'Are the subtitles too early or too late? Jellyfin can listen to a bit of the audio and move them to the right time.');
        var field = el('div');
        var label = el('label', '', 'Subtitles');
        var select = el('select');
        select.id = 'stf-track';
        label.htmlFor = select.id;
        field.append(label, select);
        var buttons = el('div', 'stf-buttons');
        var fix = el('button', buttonClass, 'Fix the timing');
        fix.type = 'button';
        var undo = el('button', buttonClass, 'Undo');
        undo.type = 'button';
        undo.hidden = true;
        buttons.append(fix, undo);
        var status = el('div', 'stf-status');
        status.setAttribute('role', 'status');
        root.append(intro, field, buttons, status);

        var itemId = null;
        var load = 0;
        var busy = false;

        function say(text, working) {
            status.textContent = '';
            if (working) status.append(el('span', 'stf-spin'));
            if (text) status.append(el('span', '', text));
        }

        function refresh() {
            if (busy) return;
            var mine = ++load;
            fix.disabled = true;
            undo.hidden = true;
            field.hidden = true;
            say('', false);
            Promise.resolve(getItem()).then(function (id) {
                if (mine !== load) return null;
                itemId = id;
                if (!id) {
                    say('Choose the season and episode first.', false);
                    return null;
                }
                return call('GET', 'Items/' + id + '/Tracks').then(function (result) {
                    if (mine !== load) return;
                    select.textContent = '';
                    result.Tracks.forEach(function (t) {
                        var option = el('option', '', t.Name);
                        option.value = t.Id;
                        option.dataset.index = t.SourceId + '/' + t.Index;
                        select.append(option);
                    });
                    if (!result.Tracks.length) {
                        say('This video has no subtitles that can be moved. Picture subtitles, as on Blu-rays, can\'t be.', false);
                        return;
                    }
                    // Start with the subtitles chosen on the page.
                    var chosen = document.querySelector('#itemDetailPage:not(.hide) .selectSubtitles');
                    var version = document.querySelector('#itemDetailPage:not(.hide) .selectSource');
                    var same = chosen && Array.prototype.find.call(select.options, function (o) {
                        return version && version.value ? o.dataset.index === version.value + '/' + chosen.value : o.dataset.index.split('/')[1] === chosen.value;
                    });
                    if (same && id === pageItemId()) select.value = same.value;
                    field.hidden = false;
                    fix.disabled = false;
                });
            }).catch(function () {
                if (mine === load) say('The subtitles of this video couldn\'t be loaded.', false);
            });
        }

        function follow(job) {
            if (job.State === 'waiting' || job.State === 'running') {
                say(job.Message, true);
                setTimeout(function () {
                    if (!root.isConnected) return; // the fix goes on without the window
                    call('GET', 'Jobs/' + job.Id).then(follow, function () {
                        busy = false;
                        fix.disabled = false;
                        say('The connection was lost. The fix may still finish by itself.', false);
                    });
                }, 1000);
                return;
            }
            busy = false;
            fix.disabled = false;
            say(job.State === 'failed' ? job.Message + ' Nothing was changed.' : job.Message, false);
            undo.hidden = !job.ChangeId;
            undo.dataset.change = job.ChangeId || '';
        }

        fix.addEventListener('click', function () {
            var track = select.value;
            busy = true;
            fix.disabled = true;
            undo.hidden = true;
            say('Starting…', true);
            call('POST', 'Items/' + itemId + '/Fix', { Id: track }).then(follow, function (error) {
                busy = false;
                fix.disabled = false;
                say(error && error.status === 429 ? 'Too many subtitles are waiting to be fixed. Try again later.' : 'This couldn\'t be started. Try again.', false);
            });
        });

        undo.addEventListener('click', function () {
            undo.disabled = true;
            call('POST', 'Changes/' + undo.dataset.change + '/Undo').then(function (result) {
                undo.hidden = true;
                say(result.Message, false);
            }, function (error) {
                var fallback = 'This couldn\'t be undone.';
                (error && error.json ? error.json() : Promise.resolve({})).then(function (r) { say(r.Message || fallback, false); }, function () { say(fallback, false); });
            }).then(function () { undo.disabled = false; });
        });

        root.refresh = refresh;
        return root;
    }

    // --- Jellyfin Enhanced's report window ---

    function reportItem(form) {
        var id = pageItemId();
        if (!id) return Promise.resolve(null);
        return api().getItem(api().getCurrentUserId(), id).then(function (item) {
            if (item.Type === 'Movie') return id;
            var season = form.querySelector('#issue-season');
            var episode = form.querySelector('#issue-episode');
            var s = season ? parseInt(season.value, 10) : NaN;
            var e = episode ? parseInt(episode.value, 10) : NaN;
            if (item.Type === 'Episode' && (!(e > 0) || (item.IndexNumber === e && (!(s >= 0) || item.ParentIndexNumber === s)))) return id;
            if (!(e > 0) || !(s >= 0)) return null;
            var series = item.Type === 'Series' ? item.Id : item.SeriesId;
            return api().getJSON(api().getUrl('Shows/' + series + '/Episodes', { season: s, userId: api().getCurrentUserId() })).then(function (result) {
                var match = result.Items.find(function (i) { return i.IndexNumber === e && i.ParentIndexNumber === s; });
                return match ? match.Id : null;
            });
        });
    }

    function extendReport(form) {
        if (form.dataset.stf) return;
        form.dataset.stf = '1';
        var group = form.querySelector('.jellyseerr-form-group');
        if (!group) return;
        var box = null;
        form.addEventListener('change', function (event) {
            var type = form.querySelector('input[name="issue-type"]:checked');
            var subtitles = !!type && type.value === '3';
            if (subtitles && !box) {
                box = panel(function () { return reportItem(form); }, 'jellyseerr-modal-button jellyseerr-modal-button-primary');
                // Below the season and episode, so what it applies to is chosen first.
                var after = form.querySelector('#jellyseerr-tv-controls-placeholder') || group;
                after.insertAdjacentElement('afterend', box);
            }
            if (box) box.hidden = !subtitles;
            if (box) box.style.display = subtitles ? '' : 'none';
            if (subtitles && (event.target.name === 'issue-type' || event.target.id === 'issue-season' || event.target.id === 'issue-episode')) {
                // The episode list is filled a moment after the season changes.
                setTimeout(box.refresh, event.target.id === 'issue-season' ? 600 : 0);
            }
        });
    }

    // --- The menu of an episode or movie ---

    function openWindow(itemId) {
        addStyle();
        var before = document.activeElement;
        var back = el('div', 'stf-back');
        var dialog = el('div', 'stf-dialog');
        dialog.setAttribute('role', 'dialog');
        dialog.setAttribute('aria-modal', 'true');
        dialog.setAttribute('aria-labelledby', 'stf-title');
        var title = el('h2', '', 'Fix subtitle timing');
        title.id = 'stf-title';
        var content = panel(function () { return itemId; }, 'raised emby-button');
        var close = el('button', 'raised emby-button', 'Close');
        close.type = 'button';
        content.querySelector('.stf-buttons').append(close);
        dialog.append(title, content);
        back.append(dialog);

        function shut() {
            document.removeEventListener('keydown', key, true);
            window.removeEventListener('hashchange', shut);
            back.remove();
            if (before && before.isConnected) before.focus();
        }
        function key(event) {
            if (event.key === 'Escape') {
                event.stopPropagation();
                shut();
            }
        }
        close.addEventListener('click', shut);
        back.addEventListener('click', function (event) { if (event.target === back) shut(); });
        document.addEventListener('keydown', key, true);
        window.addEventListener('hashchange', shut);
        document.body.append(back);
        content.refresh();
        close.focus();
    }

    function reportOffered() {
        return !!document.querySelector('#itemDetailPage:not(.hide) .jellyseerr-report-issue-icon');
    }

    // Jellyfin places its menu before the option is added, so it can reach below the screen then.
    function keepOnScreen(sheet) {
        var top = parseFloat(sheet.style.top);
        var below = top + sheet.offsetHeight - window.innerHeight + 10; // its rectangle is still growing
        if (below > 0 && top > 0) sheet.style.top = Math.max(0, top - below) + 'px';
    }

    function extendMenu(sheet) {
        if (sheet.dataset.stf || !lastItem || Date.now() - lastItem.at > 5000) return;
        var other = sheet.querySelector('.actionSheetMenuItem[data-id="addtoplaylist"],.actionSheetMenuItem[data-id="editsubtitles"],.actionSheetMenuItem[data-id="queue"]');
        if (!other) return; // some other menu, such as sorting
        sheet.dataset.stf = '1';
        var item = lastItem;
        call('GET', 'Items/' + item.id + '/Tracks').then(function (result) {
            if (!sheet.isConnected || !result.Tracks.length) return;
            if (item.page && reportOffered() && !result.AlwaysInMenu) return;
            var place = sheet.querySelector('.actionSheetMenuItem[data-id="editsubtitles"]') || other;
            var entry = place.cloneNode(true);
            entry.dataset.id = 'subtitletimingfix';
            entry.removeAttribute('autofocus');
            var icon = entry.querySelector('.actionsheetMenuItemIcon');
            if (icon) {
                icon.className = icon.className.replace(/\b(closed_caption|playlist_add|queue)\b/, '').trim() + ' av_timer';
            }
            var text = entry.querySelector('.actionSheetItemText');
            if (!text) return;
            text.textContent = 'Fix subtitle timing';
            entry.addEventListener('click', function () {
                // Jellyfin closes its menu first; it steps back in the browser's history to do that.
                setTimeout(function () { openWindow(item.id); }, 350);
            });
            place.insertAdjacentElement('afterend', entry);
            keepOnScreen(sheet);
        }, function () { });
    }

    // --- The subtitle menu of the video player ---

    var playback = null;
    var subtitleMenu = 0; // when the player's subtitle button was pressed
    var syncing = false;

    // Jellyfin's own playback manager isn't on the page for others, so ask its module loader for it.
    function manager() {
        if (playback) return playback;
        var load = null;
        try {
            (window.webpackChunk = window.webpackChunk || []).push([['subtitle-timing-fix'], {}, function (r) { load = r; }]);
            if (!load || !load.m) return null;
            Object.keys(load.m).some(function (id) {
                if (!/\.setSubtitleStreamIndex\s*=/.test(Function.prototype.toString.call(load.m[id]))) return false;
                var parts = load(id);
                playback = Object.keys(parts).map(function (k) { return parts[k]; }).find(function (v) {
                    return v && typeof v.setSubtitleStreamIndex === 'function' && typeof v.currentMediaSource === 'function';
                }) || null;
                return !!playback;
            });
        } catch (e) {
            console.warn('Subtitle Timing Fix: the player can\'t be reached', e);
        }
        return playback;
    }

    // What is playing in this browser: the item, its file and the chosen subtitles.
    function playing() {
        var m = manager();
        try {
            var player = m && m.getCurrentPlayer();
            if (!player || !m.isPlayingLocally(['Video'], player)) return null;
            var item = m.currentItem(player);
            var source = m.currentMediaSource(player);
            return item && item.Id && source ? { player: player, id: item.Id, source: source, subtitle: m.getSubtitleStreamIndex(player) } : null;
        } catch (e) {
            return null;
        }
    }

    function tracksOf(id) {
        return call('GET', 'Items/' + id + '/Tracks').then(function (result) { return result.Tracks; });
    }

    function byId(tracks, id) {
        return tracks.find(function (t) { return t.Id === id; });
    }

    function wait(ms) {
        return new Promise(function (done) { setTimeout(done, ms); });
    }

    // The tracks, once Jellyfin has noticed that a file was added or removed.
    function tracksWhen(id, ready, tries) {
        return tracksOf(id).then(function (tracks) {
            if (ready(tracks)) return tracks;
            if (!tries) throw new Error('Jellyfin did not read the video again in time');
            return wait(1000).then(function () { return tracksWhen(id, ready, tries - 1); });
        });
    }

    // A stream that starts again also plays again, so pause it once more if it was paused.
    function stayPaused(player) {
        var video = document.querySelector('.videoPlayerContainer video');
        if (!video || !video.paused) return;
        function pause() {
            stop();
            playback.pause(player);
        }
        function stop() { video.removeEventListener('playing', pause); }
        video.addEventListener('playing', pause);
        setTimeout(stop, 15000);
    }

    // Shows other subtitles in the running video. Adding or removing a file next to the video renumbers the streams after it
    // (shift), so what the player knows is renumbered first.
    function show(id, track, old, shift) {
        var now = playing();
        if (!now || now.id !== id || now.source.Id !== track.SourceId) return false;
        var m = playback;
        var streams = now.source.MediaStreams;
        var current = streams.find(function (s) { return s.Type === 'Subtitle' && s.Index === old.Index; });
        if (!current) return false;
        if (!shift && track.Index === old.Index) {
            // The same file with other times. Loaded by the browser: choose it again. Otherwise it's part of the stream, which
            // starts again when it's chosen.
            if (current.DeliveryMethod === 'External') m.setSubtitleStreamIndex(-1, now.player);
            else stayPaused(now.player);
            m.setSubtitleStreamIndex(track.Index, now.player);
            return true;
        }
        var sound = m.getAudioStreamIndex(now.player);
        var at = shift < 0 ? old.Index : track.Index;
        current.DeliveryMethod = 'External'; // so turning it off doesn't start the stream again
        m.setSubtitleStreamIndex(-1, now.player);
        if (shift) {
            if (shift < 0) streams.splice(streams.indexOf(current), 1);
            streams.forEach(function (s) {
                if (s.Index < at) return;
                s.Index += shift;
                if (s.DeliveryUrl) s.DeliveryUrl = s.DeliveryUrl.replace(/(\/Subtitles\/)\d+(\/)/, '$1' + s.Index + '$2');
            });
        }
        var stream = streams.find(function (s) { return s.Type === 'Subtitle' && s.Index === track.Index; });
        if (!stream) {
            stream = Object.assign({}, current, { Index: track.Index, IsExternal: true, IsDefault: false, DisplayTitle: track.Name });
            streams.push(stream);
        }
        var styled = /^(ass|ssa)$/i.test(stream.Codec || '');
        stream.DeliveryMethod = 'External';
        stream.IsExternalUrl = false;
        stream.DeliveryUrl = '/Videos/' + id + '/' + track.SourceId + '/Subtitles/' + track.Index + '/0/Stream.' + (styled ? 'ass' : 'vtt') + '?ApiKey=' + encodeURIComponent(api().accessToken());
        m.setSubtitleStreamIndex(track.Index, now.player);
        // Also tells the player the new number of the sound. Most browsers start the stream again at the same place for that.
        if (shift && sound !== null && sound !== undefined && sound >= at) {
            stayPaused(now.player);
            m.setAudioStreamIndex(sound + shift, now.player);
        }
        return true;
    }

    function note() {
        addStyle();
        document.querySelectorAll('.stf-note').forEach(function (n) { n.remove(); });
        var root = el('div', 'stf-note');
        var text = el('div', 'stf-status');
        text.setAttribute('role', 'status');
        var undo = el('button', '', 'Undo');
        undo.type = 'button';
        undo.hidden = true;
        var close = el('button', '', 'Close');
        close.type = 'button';
        root.append(text, undo, close);
        var timer = 0;
        function shut() {
            clearTimeout(timer);
            window.removeEventListener('hashchange', shut);
            root.remove();
        }
        close.addEventListener('click', shut);
        window.addEventListener('hashchange', shut);
        // Otherwise the player also takes these keys, and pauses.
        root.addEventListener('keydown', function (event) { if (event.key === 'Enter' || event.key === ' ') event.stopPropagation(); });
        document.body.append(root);
        return {
            undo: undo,
            say: function (message, working, seconds) {
                clearTimeout(timer);
                text.textContent = '';
                if (working) text.append(el('span', 'stf-spin'));
                text.append(el('span', '', message));
                if (seconds) timer = setTimeout(shut, seconds * 1000);
            }
        };
    }

    function finished(job) {
        if (job.State !== 'waiting' && job.State !== 'running') return Promise.resolve(job);
        return wait(1000).then(function () { return call('GET', 'Jobs/' + job.Id); });
    }

    function syncInPlayer(id, track) {
        if (syncing) return;
        syncing = true;
        var box = note();
        var later = ' Start the video again to see the difference.';
        function follow(job) {
            if (job.State !== 'waiting' && job.State !== 'running') return job;
            box.say(job.Message, true);
            return finished(job).then(follow);
        }
        box.say('Starting…', true);
        call('POST', 'Items/' + id + '/Fix', { Id: track.Id }).then(follow).then(function (job) {
            if (job.State === 'failed') {
                box.say(job.Message + ' Nothing was changed.', false, 15);
                return null;
            }
            if (!job.TrackId) {
                box.say(job.Message, false, 8);
                return null;
            }
            box.say(job.Moved, true);
            return tracksWhen(id, function (tracks) { return byId(tracks, job.TrackId) && byId(tracks, track.Id); }, 20).then(function (tracks) {
                var shift = byId(tracks, track.Id).Index - track.Index;
                return show(id, byId(tracks, job.TrackId), track, shift);
            }).catch(function (e) {
                console.warn('Subtitle Timing Fix:', e);
                return false;
            }).then(function (shown) {
                box.say(job.Moved + (shown ? '' : later), false, 15);
                if (!job.ChangeId) return;
                box.undo.hidden = false;
                box.undo.onclick = function () { putBack(id, track, job, box, later); };
            });
        }).catch(function (error) {
            box.say(error && error.status === 429 ? 'Too many subtitles are waiting to be fixed. Try again later.' : 'The connection was lost. The subtitles may still be moved.', false, 15);
        }).then(function () { syncing = false; });
    }

    function putBack(id, track, job, box, later) {
        box.undo.hidden = true;
        box.say('Putting back the original…', true);
        tracksOf(id).then(function (before) {
            return call('POST', 'Changes/' + job.ChangeId + '/Undo').then(function (result) {
                return tracksWhen(id, function (tracks) {
                    return byId(tracks, track.Id) && !(job.NewFile && byId(tracks, job.TrackId));
                }, 20).then(function (tracks) {
                    var moved = byId(before, job.TrackId);
                    var original = byId(tracks, track.Id);
                    return !!moved && !!original && show(id, original, moved, original.Index - byId(before, track.Id).Index);
                }).catch(function () { return false; }).then(function (shown) {
                    box.say(result.Message + (shown ? '' : later), false, 8);
                });
            });
        }).catch(function () { box.say('This couldn\'t be undone. An administrator can do it in the plugin\'s history.', false, 15); });
    }

    function extendSubtitleMenu(sheet) {
        if (sheet.dataset.stf || Date.now() - subtitleMenu > 5000) return;
        var chosen = null;
        var now = playing();
        if (now && now.subtitle !== null && now.subtitle >= 0) chosen = sheet.querySelector('.actionSheetMenuItem[data-id="' + now.subtitle + '"]');
        subtitleMenu = 0;
        if (!chosen) return; // turned off, or some other menu
        sheet.dataset.stf = '1';
        tracksOf(now.id).then(function (tracks) {
            var track = tracks.find(function (t) { return t.SourceId === now.source.Id && t.Index === now.subtitle; });
            if (!sheet.isConnected || !track) return;
            // It keeps the number of the chosen subtitles, so for Jellyfin pressing it changes nothing and closes the menu.
            var entry = chosen.cloneNode(true);
            entry.classList.add('stf-sync');
            entry.removeAttribute('autofocus');
            var icon = entry.querySelector('.actionsheetMenuItemIcon');
            if (icon) {
                icon.className = icon.className.replace(/\bcheck\b/, '').trim() + ' av_timer';
                icon.style.visibility = 'visible';
            }
            var text = entry.querySelector('.actionSheetItemText');
            if (!text) return;
            text.textContent = 'Sync these subtitles';
            entry.addEventListener('click', function () { setTimeout(function () { syncInPlayer(now.id, track); }, 350); });
            chosen.parentElement.append(entry);
            keepOnScreen(sheet);
        }, function () { });
    }

    document.addEventListener('click', function (event) {
        if (event.target && event.target.closest && event.target.closest('#videoOsdPage .btnSubtitles')) subtitleMenu = Date.now();
    }, true);

    function remember(event) {
        var target = event.target;
        if (!target || !target.closest || target.closest('.actionSheet')) return;
        var more = target.closest('.btnMoreCommands');
        var card = target.closest('[data-id][data-type]');
        var id = card ? card.getAttribute('data-id') : (more ? pageItemId() : null);
        if (id && (!card || /^(Episode|Movie|Video|MusicVideo)$/.test(card.getAttribute('data-type')))) {
            lastItem = { id: id, page: !card, at: Date.now() };
        } else if (more || card) {
            lastItem = null;
        }
    }

    ['click', 'contextmenu', 'touchstart'].forEach(function (name) { document.addEventListener(name, remember, { capture: true, passive: true }); });
    document.addEventListener('keydown', function (event) { if (event.key === 'Enter') remember(event); }, true);

    var queued = false;
    function look() {
        queued = false;
        if (!api() || !api().getCurrentUserId || !api().getCurrentUserId()) return;
        document.querySelectorAll('.jellyseerr-issue-form').forEach(extendReport);
        document.querySelectorAll('.actionSheet').forEach(function (sheet) {
            if (subtitleMenu) extendSubtitleMenu(sheet);
            else extendMenu(sheet);
        });
    }

    // Both windows are put straight into the page's body, so only that is watched.
    new MutationObserver(function (changes) {
        if (!queued && changes.some(function (c) { return c.addedNodes.length; })) {
            queued = true;
            requestAnimationFrame(look);
        }
    }).observe(document.body || document.documentElement, { childList: true });
})();
