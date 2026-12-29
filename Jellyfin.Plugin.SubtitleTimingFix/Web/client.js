/*
 * Subtitle Timing Fix: lets people ask for subtitles to be moved to the right time.
 * The option is in Jellyfin Enhanced's "Report an issue" window, under Subtitles. Where that window isn't offered, it's in
 * the menu (⋮) of the episode or movie. The video player's subtitle menu has it too, and shows the moved subtitles right away.
 * That menu also offers subtitles made from the sound, where the administrator allows them.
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
            '.stf-note [hidden]{display:none}',
            '.stf-heard{position:fixed;left:0;right:0;bottom:0;display:flex;flex-direction:column;align-items:center;font-size:170%;text-align:center;pointer-events:none;padding-bottom:env(safe-area-inset-bottom)}',
            '.stf-heard div{max-width:min(70%,24em);padding:.05em .4em;margin-bottom:1.35em;white-space:pre-line;color:#fff;text-shadow:#000 0 0 .3em;line-height:1.35;background:rgba(0,0,0,.6);border-radius:.2em}',
            '@media (max-width:40em){.stf-heard{font-size:105%}.stf-heard div{max-width:94%}}'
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
            return item && item.Id && source ? { player: player, id: item.Id, type: item.Type, source: source, subtitle: m.getSubtitleStreamIndex(player) } : null;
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
            shut: shut,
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

    // A copy of a line of Jellyfin's menu, with another name and icon. It keeps the number of the chosen subtitles, so for
    // Jellyfin pressing it changes nothing and closes the menu.
    function menuEntry(like, name, icon, pressed) {
        var entry = like.cloneNode(true);
        entry.removeAttribute('autofocus');
        var picture = entry.querySelector('.actionsheetMenuItemIcon');
        if (picture) {
            picture.className = picture.className.replace(/\bcheck\b/, '').trim() + ' ' + icon;
            picture.style.visibility = 'visible';
        }
        var text = entry.querySelector('.actionSheetItemText');
        if (!text) return null;
        text.textContent = name;
        entry.addEventListener('click', function () { setTimeout(pressed, 350); });
        return entry;
    }

    function extendSubtitleMenu(sheet) {
        if (sheet.dataset.stf || Date.now() - subtitleMenu > 5000) return;
        var now = playing();
        subtitleMenu = 0;
        if (!now) return;
        var number = now.subtitle === null || now.subtitle === undefined ? -1 : now.subtitle;
        var chosen = sheet.querySelector('.actionSheetMenuItem[data-id="' + number + '"]');
        if (!chosen) return; // some other menu
        sheet.dataset.stf = '1';
        addListenEntry(sheet, chosen, now);
        if (number < 0) return; // turned off, so there's nothing to sync
        tracksOf(now.id).then(function (tracks) {
            var track = tracks.find(function (t) { return t.SourceId === now.source.Id && t.Index === now.subtitle; });
            if (!sheet.isConnected || !track) return;
            var entry = menuEntry(chosen, 'Sync these subtitles', 'av_timer', function () { syncInPlayer(now.id, track); });
            if (!entry) return;
            entry.classList.add('stf-sync');
            chosen.parentElement.append(entry);
            keepOnScreen(sheet);
        }, function () { });
    }

    // --- Subtitles made from the sound ---

    var offered = null; // where the administrator allows them
    var askedAt = 0;
    var heard = null; // the ones being shown

    function isLive(now) { return now.type === 'TvChannel' || !!now.source.LiveStreamId; }

    function mayListen(now) { return !!offered && (isLive(now) ? offered.LiveTv : offered.Videos); }

    function addListenEntry(sheet, chosen, now) {
        if (!mayListen(now)) return;
        var on = !!heard;
        // Choosing anything else, also "Off", ends them.
        sheet.querySelectorAll('.actionSheetMenuItem').forEach(function (other) {
            if (/^-?\d+$/.test(other.dataset.id || '')) other.addEventListener('click', function () { stopHeard(); });
        });
        var entry = menuEntry(chosen, 'Make subtitles from the sound', on ? 'check' : 'hearing', function () {
            if (heard) return;
            if (isLive(now)) startHeard();
            else warn(startHeard);
        });
        if (!entry) return;
        entry.classList.add('stf-listen');
        if (on) {
            var mark = chosen.querySelector('.actionsheetMenuItemIcon');
            if (mark) mark.style.visibility = 'hidden';
        }
        chosen.parentElement.append(entry);
        keepOnScreen(sheet);
    }

    function warn(go) {
        addStyle();
        var before = document.activeElement;
        var back = el('div', 'stf-back');
        var dialog = el('div', 'stf-dialog');
        dialog.setAttribute('role', 'alertdialog');
        dialog.setAttribute('aria-modal', 'true');
        dialog.setAttribute('aria-labelledby', 'stf-title');
        dialog.setAttribute('aria-describedby', 'stf-warning');
        var title = el('h2', '', 'Make subtitles from the sound?');
        title.id = 'stf-title';
        var text = el('div', 'stf-panel');
        text.id = 'stf-warning';
        text.append(
            el('p', '', 'These subtitles can be less accurate than normal ones, and making them can slow down your stream.'),
            el('p', '', 'If this video has other subtitles, it\'s recommended to use those instead.'));
        var buttons = el('div', 'stf-buttons');
        var no = el('button', 'raised emby-button', 'Cancel');
        no.type = 'button';
        var yes = el('button', 'raised emby-button', 'Make them anyway');
        yes.type = 'button';
        buttons.append(no, yes);
        dialog.append(title, text, buttons);
        back.append(dialog);
        function shut() {
            document.removeEventListener('keydown', key, true);
            window.removeEventListener('hashchange', shut);
            back.remove();
            if (before && before.isConnected) before.focus();
        }
        // The player listens to keys too: space would pause the video instead of pressing the button.
        function key(event) {
            event.stopPropagation();
            if (event.key === 'Escape') {
                event.preventDefault();
                shut();
            } else if (event.key === 'Tab' || /^Arrow/.test(event.key)) {
                event.preventDefault();
                (document.activeElement === no ? yes : no).focus();
            }
        }
        no.addEventListener('click', shut);
        yes.addEventListener('click', function () { shut(); go(); });
        back.addEventListener('click', function (event) {
            event.stopPropagation(); // otherwise the player pauses
            if (event.target === back) shut();
        });
        document.addEventListener('keydown', key, true);
        window.addEventListener('hashchange', shut);
        document.body.append(back);
        no.focus();
    }

    function videoElement() { return document.querySelector('.videoPlayerContainer video'); }

    // Where the player is, in seconds.
    function position(now) {
        var video = videoElement();
        if (isLive(now)) return video ? video.currentTime : 0;
        return (playback.getCurrentTicks(now.player) || 0) / 1e7;
    }

    // What the subtitles belong to. Something else means starting again.
    function showing(now) {
        var sound = playback.getAudioStreamIndex(now.player);
        return isLive(now) ? now.id + '/' + playback.playSessionId(now.player) : now.id + '/' + now.source.Id + '/' + sound;
    }

    function startHeard() {
        var now = playing();
        if (heard || !now) return;
        if (now.subtitle !== null && now.subtitle >= 0) playback.setSubtitleStreamIndex(-1, now.player); // not two at the same time
        addStyle();
        var screen = el('div', 'stf-heard');
        screen.setAttribute('aria-hidden', 'true');
        screen.append(el('div'));
        // Next to the video, below the player's buttons.
        (document.querySelector('.videoPlayerContainer') || document.body).append(screen);
        heard = { screen: screen, box: null, began: Date.now(), away: 0, of: null, id: null, lines: [], count: 0, late: 0, asking: false, lost: 0, settled: false, holding: false, asked: 0 };
        ownStyle(screen.firstChild);
        begin(now);
        heard.draw = setInterval(draw, 100);
        heard.ask = setInterval(ask, 1000);
    }

    function begin(now) {
        var mine = heard;
        if (mine.id) tell('Listen/' + mine.id + '/Stop');
        var of = showing(now);
        mine.of = of;
        mine.id = null;
        mine.lines = [];
        mine.count = 0;
        mine.late = 0;
        mine.settled = false;
        letGo(mine);
        if (!mine.box) mine.box = note();
        mine.box.say('Getting the subtitles ready…', true);
        var live = isLive(now);
        call('POST', 'Listen', {
            ItemId: live ? null : now.id,
            SourceId: now.source.Id,
            AudioIndex: live ? null : playback.getAudioStreamIndex(now.player),
            PlaySession: playback.playSessionId(now.player),
            At: Math.max(0, position(now))
        }).then(function (result) {
            if (heard !== mine || mine.of !== of) {
                tell('Listen/' + result.Id + '/Stop');
                return;
            }
            mine.id = result.Id;
            take(result, now);
        }, function (error) {
            if (heard !== mine || mine.of !== of) return;
            stopHeard(error && error.status === 403 ? 'Subtitles made from the sound were turned off by an administrator.'
                : error && error.status === 404 ? 'Subtitles can\'t be made from the sound of this ' + (live ? 'channel.' : 'video.')
                    : 'The connection was lost.');
        });
    }

    // Without waiting for the answer, which has no text in it.
    function tell(path) {
        api().ajax({ type: 'POST', url: api().getUrl('SubtitleTimingFix/' + path) }).then(function () { }, function () { });
    }

    function letGo(mine) {
        if (!mine.holding) return;
        mine.holding = false;
        var video = videoElement();
        if (video && video.paused) video.play().catch(function () { });
    }

    function stopHeard(why) {
        var mine = heard;
        if (!mine) return;
        heard = null;
        clearInterval(mine.draw);
        clearInterval(mine.ask);
        letGo(mine);
        mine.screen.remove();
        if (mine.id) tell('Listen/' + mine.id + '/Stop');
        if (why) (mine.box || note()).say(why, false, 15);
        else if (mine.box) mine.box.shut();
    }

    function ask() {
        var mine = heard;
        if (!mine) return;
        var now = playing();
        if (!now) {
            // Also between two episodes, for a moment.
            mine.away = mine.away || Date.now();
            if (Date.now() - mine.away > 10000) stopHeard();
            return;
        }
        mine.away = 0;
        if (now.subtitle !== null && now.subtitle >= 0 && Date.now() - mine.began > 3000) {
            stopHeard(); // someone chose other subtitles
            return;
        }
        if (!mayListen(now)) {
            stopHeard();
            return;
        }
        if (mine.of !== showing(now)) {
            var video = videoElement();
            if (video && video.readyState > 1) begin(now);
            return;
        }
        if (!mine.id || (mine.asking && Date.now() - mine.asked < 15000)) return;
        mine.asking = true;
        mine.asked = Date.now();
        var id = mine.id;
        var paused = !!(videoElement() || {}).paused && !mine.holding;
        call('GET', 'Listen/' + id + '?after=' + mine.count + '&at=' + Math.max(0, position(now)).toFixed(2) + '&paused=' + paused).then(function (result) {
            mine.asking = false;
            mine.lost = 0;
            if (heard === mine && mine.id === id) take(result, now);
        }, function (error) {
            mine.asking = false;
            if (heard !== mine || mine.id !== id) return;
            if (error && error.status === 404) begin(now); // Jellyfin was restarted
            else if (++mine.lost > 10) stopHeard('The connection was lost.');
        });
    }

    function take(result, now) {
        var mine = heard;
        var live = isLive(now);
        if (result.State === 'unavailable' || result.State === 'failed') {
            stopHeard(result.Message);
            return;
        }
        if (result.State === 'ended') {
            mine.of = null; // starts again if something is still playing
            mine.id = null;
            return;
        }
        if (result.State === 'starting') {
            if (mine.box) mine.box.say(result.Message || 'Getting the subtitles ready…', true);
        } else if (mine.box && (mine.settled || !live)) {
            mine.box.shut();
            mine.box = null;
        }
        if (result.State === 'running' && live && !mine.settled) settle(mine, result);
        if (!result.Lines.length) return;
        mine.count += result.Lines.length;
        mine.lines = mine.lines.concat(result.Lines).sort(function (a, b) { return a.Start - b.Start; });
        if (live && mine.settled) {
            // Behind anyway, for example because the person went to the newest part: then they're shown as late as they come.
            var off = Math.max.apply(null, result.Lines.map(function (l) { return position(now) - l.Start; }));
            mine.late = Math.min(10, off > mine.late ? off : off > 0 ? mine.late : 0);
        }
    }

    // A channel is played right as it comes in, and words take a few seconds to recognize. So go back a bit, once.
    function settle(mine, result) {
        var video = videoElement();
        if (!video) return;
        var first = video.seekable.length ? video.seekable.start(0) : 0;
        var target = result.Edge - result.Behind;
        if (target < first) {
            // The channel was only just turned on, so there's nothing to go back to yet.
            if (video.currentTime > first + 1) video.currentTime = first + 0.05;
            if (!video.paused) {
                mine.holding = true;
                video.pause();
            }
            if (mine.box) mine.box.say('The channel starts again in ' + Math.ceil(first - target) + ' seconds, with subtitles…', true);
            return;
        }
        if (!mine.holding && video.currentTime > target + 1) video.currentTime = target;
        mine.settled = true;
        letGo(mine);
    }

    function draw() {
        var mine = heard;
        var now = mine && playing();
        if (!now) return;
        var text = '';
        if (mine.of === showing(now)) {
            var at = position(now) - mine.late;
            for (var i = mine.lines.length - 1; i >= 0; i--) {
                if (mine.lines[i].Start <= at) {
                    if (mine.lines[i].End > at) text = mine.lines[i].Text;
                    break;
                }
            }
        }
        var place = mine.screen.firstChild;
        if (place.textContent !== text) place.textContent = text;
        mine.screen.style.visibility = text ? 'visible' : 'hidden';
    }

    // The person's own choices for subtitles, as far as they're simple.
    function ownStyle(place) {
        var chosen = {};
        try {
            chosen = JSON.parse(localStorage.getItem(api().getCurrentUserId() + '-localplayersubtitleappearance3') || '{}');
        } catch (e) { /* the usual look */ }
        place.style.fontSize = { smaller: '.8em', small: '1em', large: '1.72em', larger: '2em', extralarge: '2.2em' }[chosen.textSize] || '1.36em';
        if (chosen.textWeight === 'bold') place.style.fontWeight = 'bold';
        if (chosen.textColor) place.style.color = chosen.textColor;
        if (chosen.textBackground) place.style.background = chosen.textBackground;
        var line = parseInt(chosen.verticalPosition, 10);
        if (line >= 0) {
            place.parentElement.style.bottom = 'auto';
            place.parentElement.style.top = '0';
            place.style.marginTop = 1.35 * line + 'em';
        } else if (line < 0) {
            place.style.marginBottom = 1.35 * Math.abs(line + 1) + 'em';
        }
    }

    // Jellyfin hides its subtitle button when a video has no subtitles.
    setInterval(function () {
        var button = document.querySelector('#videoOsdPage:not(.hide) .btnSubtitles');
        if (!button || !api() || !api().getCurrentUserId()) return;
        if (Date.now() - askedAt > 60000) {
            askedAt = Date.now();
            call('GET', 'Listen').then(function (result) { offered = result; }, function () { });
        }
        if (!button.classList.contains('hide')) return;
        var now = playing();
        if (now && mayListen(now)) button.classList.remove('hide');
    }, 1000);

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
