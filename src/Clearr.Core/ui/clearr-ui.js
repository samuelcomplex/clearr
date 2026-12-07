/*
 * Clearr UI — shared by the Clearr app and the Clearr Jellyfin plugin.
 *
 *   var ui = ClearrUI.mount(rootElement, {
 *       host: 'app' | 'plugin',
 *       api: function (path, method, body) { return Promise<json> },   // rejects with Error (.status, .body)
 *       onStatus: function (status) {},                                 // optional
 *       onReady: function () {},                                        // optional: language loaded, UI drawn
 *       onNavigate: function (page) {},                                 // optional
 *       language: 'sv-SE'                                               // optional: follow the host's language (the plugin
 *                                                                       // passes Jellyfin's); otherwise the Language setting
 *   });
 *   ui.show('shows' | 'movies' | 'history' | 'settings' | 'logs');   // logs: app only
 *
 * Text comes from lang-<code>.json next to this file (English is the fallback for anything missing).
 * ClearrUI.t(key, args) translates; ClearrUI.translate(element) fills [data-i18n] / [data-i18n-placeholder].
 */
(function () {
    'use strict';

    // ---------------------------------------------------------------- translations
    var LANGUAGES = { en: 'English', sv: 'Svenska' };
    var base = (function () {
        var s = document.currentScript && document.currentScript.src;
        return s ? s.replace(/[^/?#]*([?#].*)?$/, '') : 'ui/';
    })();
    var dict = {}, fallback = {}, current = 'en';

    function fetchLang(code) {
        return fetch(base + 'lang-' + code + '.json', { cache: 'no-cache' }).then(function (r) { return r.ok ? r.json() : {}; }).catch(function () { return {}; });
    }

    function baseCode(code) { return String(code || '').toLowerCase().split(/[-_]/)[0]; }

    /**
     * Picks the language. A host language (Jellyfin's) is followed exactly, falling back to English;
     * otherwise the setting, else the browser's first supported language, else English.
     */
    function pick(setting, hostLanguage) {
        if (hostLanguage) return LANGUAGES[baseCode(hostLanguage)] ? baseCode(hostLanguage) : 'en';
        if (setting && LANGUAGES[baseCode(setting)]) return baseCode(setting);
        var wanted = (navigator.languages || [navigator.language || 'en']).map(baseCode);
        for (var i = 0; i < wanted.length; i++) if (LANGUAGES[wanted[i]]) return wanted[i];
        return 'en';
    }

    function loadLanguage(setting, hostLanguage) {
        var code = pick(setting, hostLanguage);
        var en = Object.keys(fallback).length ? Promise.resolve(fallback) : fetchLang('en');
        return en.then(function (e) {
            fallback = e;
            return code === 'en' ? e : fetchLang(code);
        }).then(function (d) { dict = d; current = code; document.documentElement.setAttribute('data-clearr-lang', code); return code; });
    }

    function people(list) {
        return list.map(function (p) {
            var flags = (p.flags || []).map(function (f) { return t('flagInline.' + f); });
            return t('reason.person', { name: p.name, watched: p.watched, total: p.total, flags: flags.length ? ', ' + flags.join(', ') : '' });
        }).join(', ');
    }

    /** Translates a key; {name} placeholders are filled from args (messages and people lists are rendered too). */
    function t(key, args) {
        var s = dict[key] != null ? dict[key] : fallback[key] != null ? fallback[key] : key;
        if (args) {
            Object.keys(args).forEach(function (k) {
                var v = args[k];
                var text = v == null ? '' : Array.isArray(v) ? people(v) : typeof v === 'object' && v.code ? msg(v) : String(v);
                s = s.split('{' + k + '}').join(text);
            });
        }
        return s;
    }

    function has(key) { return dict[key] != null || fallback[key] != null; }

    /** Renders a server message ({ code, args }). */
    function msg(m) { return m ? t(m.code, m.args) : ''; }

    function translate(rootEl) {
        Array.prototype.forEach.call(rootEl.querySelectorAll('[data-i18n]'), function (e) { e.textContent = t(e.getAttribute('data-i18n')); });
        Array.prototype.forEach.call(rootEl.querySelectorAll('[data-i18n-placeholder]'), function (e) { e.placeholder = t(e.getAttribute('data-i18n-placeholder')); });
    }

    // ---------------------------------------------------------------- helpers
    function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
    function fmtSize(b) { if (!b) return '0 GB'; var gb = b / 1073741824; return gb >= 1 ? gb.toFixed(gb >= 100 ? 0 : 1) + ' GB' : Math.max(1, Math.round(b / 1048576)) + ' MB'; }
    function fmtDate(d) { if (!d) return ''; var x = new Date(d); return isNaN(x) ? '' : x.toLocaleString(current); }
    function e(key, args) { return esc(t(key, args)); }

    /** An ⓘ that explains something on hover, or on tap/focus on touch screens (clicking it never ticks a box; see mount). */
    /** The settings sub-pages, in menu order. */
    function settingsSubs(host) { return ['connections', 'cleanup', 'keeping', 'viewers', 'notifications'].concat(host === 'app' ? ['general'] : []).concat(['backup']); }

    function infoTip(key) { return key ? ' <span class="cl-info" tabindex="0" role="note" aria-label="' + e(key) + '" data-tip="' + e(key) + '">ⓘ</span>' : ''; }

    function template(host) {
        var app = host === 'app';
        var conn = function (svc, title, note, ph, keyHint) {
            return '<div class="cl-conn">' +
                '<h3>' + title + ' <span class="cl-opt">' + e(note) + '</span></h3>' +
                '<label>' + e('settings.url') + '<input name="' + svc + '.url" placeholder="' + ph + '"></label>' +
                '<label>' + e('settings.apiKey') + '<input name="' + svc + '.apiKey" type="password" placeholder="' + e(keyHint) + '"></label>' +
                '<button type="button" class="cl-btn cl-small cl-test" data-test="' + svc + '">' + e('settings.test') + '</button><span class="cl-test-result"></span></div>';
        };
        var info = infoTip;
        var subs = settingsSubs(host);
        var subOpen = function (key) {
            return '<div class="cl-sub cl-hidden" data-sub="' + key + '"><div class="cl-sub-head"><h2>' + e('sub.' + key) + '</h2>' +
                (key === 'backup' ? '' : '<button type="button" class="cl-btn cl-small" data-reset="' + key + '">' + e('settings.resetDefaults') + '</button>') + '</div>';
        };
        var check = function (name, key, tip) { return '<label class="cl-check"><input type="checkbox" name="' + name + '"> ' + e(key) + info(tip) + '</label>'; };
        var modeSelect = function (name, labelKey) {
            return '<label>' + e(labelKey) + info('tip.mode') + '<select name="' + name + '">' +
                ['Off', 'DryRun', 'Delete'].map(function (m) { return '<option value="' + m + '">' + e('modeOption.' + m) + '</option>'; }).join('') + '</select></label>';
        };
        var time = function (name) { return app ? '<label>' + e('settings.dailyRunAt') + '<input name="' + name + '" type="time"></label>' : ''; };
        return '' +
            '<div class="cl-banner cl-hidden" data-el="banner"></div>' +
            '<div class="cl-problems cl-hidden" data-el="problems"></div>' +

            '<section class="cl-page" data-page="library">' +
            '  <h1 data-el="libTitle"></h1>' +
            '  <div class="cl-toolbar">' +
            '    <select data-el="filter" aria-label="' + e('library.filter') + '">' +
            ['all', 'ready', 'flagged', 'watching', 'untouched', 'kept', 'unmanaged'].map(function (f) { return '<option value="' + f + '">' + e('filter.' + f) + '</option>'; }).join('') +
            '    </select>' +
            '    <input type="search" data-el="search" placeholder="' + e('library.search') + '" aria-label="' + e('library.search') + '">' +
            '    <button class="cl-btn" data-el="refresh">' + e('library.refresh') + '</button>' +
            '    <button class="cl-btn" data-el="preview">' + e('library.preview') + '</button>' +
            '    <button class="cl-btn cl-danger cl-hidden" data-el="deleteNow">' + e('library.deleteNow') + '</button>' +
            '  </div>' +
            '  <div class="cl-note" data-el="modeNote"></div>' +
            '  <div class="cl-result cl-hidden" data-el="result"></div>' +
            '  <div data-el="warnings"></div>' +
            '  <div data-el="leaving"></div>' +
            '  <div class="cl-muted cl-summary" data-el="summary"></div>' +
            '  <div data-el="list"></div>' +
            '</section>' +

            '<section class="cl-page" data-page="history"><h1>' + e('nav.history') + '</h1><div data-el="stats"></div><div data-el="history"></div></section>' +

            (app ? '<section class="cl-page" data-page="logs"><h1>' + e('nav.logs') + '</h1>' +
                '<div class="cl-toolbar"><button class="cl-btn" data-el="refreshLogs">' + e('library.refresh') + '</button><span class="cl-muted cl-small" data-el="logFiles"></span></div>' +
                '<p class="cl-hint">' + e('logs.hint') + '</p>' +
                '<div class="cl-log" data-el="log"></div></section>' : '') +

            '<section class="cl-page" data-page="settings"><h1>' + e('nav.settings') + '</h1>' +
            // Sub-pages like Sonarr/Radarr; the app also lists them in its sidebar (opts.subNav === 'sidebar').
            '<nav class="cl-subnav" data-el="subnav">' + subs.map(function (k) { return '<button type="button" data-sub-link="' + k + '">' + e('sub.' + k) + '</button>'; }).join('') + '</nav>' +
            '<form class="cl-settings" data-el="form" autocomplete="off">' +
            subOpen('connections') +
            (app ? conn('jellyfin', 'Jellyfin', 'settings.required', 'http://192.168.1.6:8096', 'settings.jellyfinKeyHint') : '') +
            conn('sonarr', 'Sonarr', 'settings.forShows', 'http://192.168.1.6:8989', 'settings.arrKeyHint') +
            conn('radarr', 'Radarr', 'settings.forMovies', 'http://192.168.1.6:7878', 'settings.arrKeyHint') +
            conn('seerr', 'Seerr', 'settings.seerrNote', 'http://192.168.1.6:5055', 'settings.seerrKeyHint') +
            '<p class="cl-hint">' + e('settings.arrHint') + '</p>' +
            (app ? '' : check('allowDirectDelete', 'settings.allowDirectDelete', 'tip.allowDirectDelete')) +
            '</div>' +
            subOpen('cleanup') +
            '<p class="cl-hint">' + e(app ? 'settings.modesHint' : 'settings.modesHintPlugin') + '</p>' +
            '<h3>' + e('nav.shows') + '</h3>' +
            modeSelect('showsMode', 'settings.mode') + time('showsScheduleTime') +
            check('deleteSeasons', 'settings.deleteSeasons', 'tip.deleteSeasons') +
            check('deleteShows', 'settings.deleteShows', 'tip.deleteShows') +
            check('requireEndedForShowDelete', 'settings.requireEnded', 'tip.requireEnded') +
            check('protectLatestSeasonOfContinuing', 'settings.protectLatest', 'tip.protectLatest') +
            check('includeSpecials', 'settings.includeSpecials', 'tip.includeSpecials') +
            '<label>' + e('settings.dailyTag') + info('tip.dailyTag') + '<input name="dailyTag" class="cl-tagbox" placeholder="daily" autocomplete="off"><span class="cl-hint">' + e('settings.dailyTagHint') + '</span></label>' +
            '<h3>' + e('nav.movies') + '</h3>' +
            modeSelect('moviesMode', 'settings.mode') + time('moviesScheduleTime') +
            (app ? '<p class="cl-hint">' + e('settings.timeZoneHint') + '</p>' : '') +
            '<h3>' + e('settings.both') + '</h3>' +
            '<label>' + e('settings.maxGb') + info('tip.maxGb') + '<input name="maxDeleteGbPerRun" type="number" min="0"><span class="cl-hint">' + e('settings.maxGbHint') + '</span></label>' +
            '<label>' + e('settings.grace') + info('tip.grace') + '<input name="graceDays" type="number" min="0"></label>' +
            '<label>' + e('settings.freeSpace') + info('tip.freeSpace') + '<input name="freeSpaceTargetGb" type="number" min="0"><span class="cl-hint">' + e('settings.freeSpaceHint') + '</span></label>' +
            check('refreshJellyfinAfterCleanup', 'settings.refreshJellyfin', 'tip.refreshJellyfin') +
            '</div>' +
            subOpen('keeping') +
            '<label>' + e('settings.keepTag') + info('tip.keepTags') + '<input name="keepTag" class="cl-tagbox" data-multi="1" autocomplete="off"><span class="cl-hint">' + e('settings.keepTagHint') + '</span></label>' +
            check('keepFavorites', 'settings.keepFavorites', 'tip.keepFavorites') +
            check('leavingSoonCollection', 'leaving.enable', 'leaving.how') +
            '<label>' + e('leaving.name') + '<input name="leavingSoonName"></label>' +
            '<h3>' + e('roots.title') + '</h3><p class="cl-hint">' + e('roots.hint') + '</p><div data-el="roots" class="cl-users"></div>' +
            check('confirmLetGo', 'settings.confirmLetGo', 'tip.confirmLetGo') +
            '</div>' +
            subOpen('viewers') +
            '<h3>' + e('settings.droppedOff') + '</h3>' +
            '<label>' + e('settings.inactiveDays') + info('tip.inactiveDays') + '<input name="inactiveDays" type="number" min="1"></label>' +
            '<label>' + e('settings.sampledMax') + info('tip.sampled') + '<input name="sampledMaxEpisodes" type="number" min="0"></label>' +
            check('abandonedUsersBlockCleanup', 'settings.abandonedBlock', 'tip.abandoned') +
            '<h3>' + e('settings.users') + info('tip.users') + '</h3><p class="cl-hint">' + e('settings.usersHint') + '</p><div data-el="users" class="cl-users"></div>' +
            '<h3>Seerr</h3>' +
            check('waitForRequester', 'settings.waitForRequester', 'tip.waitForRequester') +
            '</div>' +
            subOpen('notifications') +
            '<p class="cl-hint">' + e('notify.hint') + '</p>' +
            '<label>' + e('notify.ntfyUrl') + '<input name="notifications.ntfyUrl" placeholder="https://ntfy.sh/my-clearr"></label>' +
            '<label>' + e('notify.ntfyToken') + '<input name="notifications.ntfyToken" type="password" autocomplete="off"><span class="cl-hint">' + e('notify.ntfyTokenHint') + '</span></label>' +
            '<label>' + e('notify.discord') + '<input name="notifications.discordWebhookUrl" type="password" autocomplete="off" placeholder="https://discord.com/api/webhooks/…"></label>' +
            '<label>' + e('notify.webhook') + '<input name="notifications.webhookUrl" placeholder="https://…"><span class="cl-hint">' + e('notify.webhookHint') + '</span></label>' +
            check('notifications.includeDryRuns', 'notify.includeDryRuns') +
            '<label>' + e('notify.language') + '<select name="notifications.language"><option value="">' + e(app ? 'notify.languageAutoApp' : 'notify.languageAutoPlugin') + '</option>' +
                Object.keys(LANGUAGES).map(function (c) { return '<option value="' + c + '">' + esc(LANGUAGES[c]) + '</option>'; }).join('') + '</select></label>' +
            '<button type="button" class="cl-btn cl-small" data-el="testNotify">' + e('notify.test') + '</button><span data-el="notifyResult" class="cl-test-result"></span>' +
            '<p class="cl-hint">' + e('notify.summaryHint', { path: host === 'app' ? '/api/summary' : '/Clearr/summary' }) + '</p>' +
            '</div>' +
            // The plugin follows the Jellyfin user's display language, so only the app has a Language setting.
            (app ? subOpen('general') +
                '<label>' + e('settings.language') + '<select name="language"><option value="">' + e('settings.languageAuto') + '</option>' +
                Object.keys(LANGUAGES).map(function (c) { return '<option value="' + c + '">' + esc(LANGUAGES[c]) + '</option>'; }).join('') + '</select></label>' +
                check('debugLogging', 'settings.debugLogging', 'tip.debugLogging') +
            '<h3>' + e('settings.security') + '</h3><p class="cl-hint" data-el="pwState"></p>' +
                '<label>' + e('settings.newPassword') + '<input data-el="newPassword" type="password" autocomplete="new-password" placeholder="' + e('settings.newPasswordPlaceholder') + '"></label>' +
                '<label class="cl-check cl-hidden" data-el="clearPwRow"><input type="checkbox" data-el="clearPassword"> ' + e('settings.removePassword') + '</label>' +
                '<label>' + e('settings.apiKey') + ' <span class="cl-hint">' + e('settings.apiKeyHint') + '</span><input data-el="apiKey" readonly></label>' +

                '<h3>HTTPS</h3>' +
                '<p class="cl-hint">' + e('https.hint') + '</p>' +
                '<p class="cl-hint" data-el="httpsState"></p>' +
                check('https.enabled', 'https.enable') +
                '<label>' + e('https.port') + '<input name="https.port" type="number" min="1" max="65535"><span class="cl-hint">' + e('https.portHint') + '</span></label>' +
                '<label>' + e('https.certificate') + '<input name="https.certificatePath" placeholder="' + e('https.certificatePlaceholder') + '"><span class="cl-hint">' + e('https.certificateHint') + '</span></label>' +
                '<label>' + e('https.key') + '<input name="https.keyPath" placeholder="/certs/privkey.pem"><span class="cl-hint">' + e('https.keyHint') + '</span></label>' +
                '<label>' + e('https.password') + '<input name="https.certificatePassword" type="password" autocomplete="off"><span class="cl-hint">' + e('https.passwordHint') + '</span></label>' +
                '<button type="button" class="cl-btn cl-small" data-el="checkCert">' + e('https.check') + '</button><span data-el="certResult" class="cl-test-result"></span>' +
                '<div data-el="restartRow" class="cl-banner cl-hidden cl-restart-row">' + e('https.restartNeeded') + ' <button type="button" class="cl-btn cl-small cl-primary" data-el="restart">' + e('https.restart') + '</button></div>' +
                '</div>' : '') +
            '<div class="cl-save-row" data-el="saveRow"><button type="submit" class="cl-btn cl-primary">' + e('settings.save') + '</button><span data-el="saveMsg"></span></div>' +
            subOpen('backup') +
            '<p class="cl-hint">' + e('backups.hint') + '</p>' +
            '<button type="button" class="cl-btn cl-small cl-primary" data-el="backupNow">' + e('backups.now') + '</button> <span data-el="backupsMsg" class="cl-test-result"></span>' +
            '<div data-el="backupList"></div>' +
            '<h3>' + e('backup.fileTitle') + '</h3>' +
            '<p class="cl-hint">' + e('backup.hint') + '</p>' +
            '<button type="button" class="cl-btn cl-small" data-el="exportBackup">' + e('backup.export') + '</button> ' +
            '<button type="button" class="cl-btn cl-small" data-el="importBackup">' + e('backup.import') + '</button>' +
            '<input type="file" accept=".json,application/json" data-el="backupFile" class="cl-hidden">' +
            '<span data-el="backupMsg" class="cl-test-result"></span>' +
            '</div>' +
            '</form></section>';
    }

    function mount(root, opts) {
        // An ⓘ inside a label would tick its box or focus its field; keep the tap on the ⓘ so its explanation shows.
        root.addEventListener('click', function (ev) {
            var tip = ev.target.closest && ev.target.closest('.cl-info');
            if (tip) { ev.preventDefault(); tip.focus(); }
        });
        // Open the explanation towards the side with more room, so it never runs off the screen.
        var placeTip = function (ev) {
            var tip = ev.target.closest && ev.target.closest('.cl-info');
            if (tip) tip.classList.toggle('cl-tip-left', tip.getBoundingClientRect().left > window.innerWidth / 2);
        };
        root.addEventListener('mouseover', placeTip);
        root.addEventListener('focusin', placeTip);
        var host = opts.host || 'app';
        var api = opts.api;
        var state = { status: null, report: null, page: 'shows', open: {}, settings: null, users: [], excluded: [] };
        root.classList.add('clearr');
        root.setAttribute('data-host', host);
        var el = function (name) { return root.querySelector('[data-el="' + name + '"]'); };
        var all = function (sel) { return Array.prototype.slice.call(root.querySelectorAll(sel)); };
        var form;

        // The language comes from the settings (via status), so status loads first, then the UI is drawn.
        var ready = api('status').then(function (s) {
            state.status = s;
            return loadLanguage(s.language, opts.language);
        }).then(function () {
            root.innerHTML = template(host);
            form = el('form');
            wire();
            renderStatus();
            if (opts.onStatus) opts.onStatus(state.status);
            if (opts.onReady) opts.onReady();
        });

        // ------------------------------------------------------------ status
        function loadStatus() {
            return api('status').then(function (s) { state.status = s; renderStatus(); if (opts.onStatus) opts.onStatus(s); return s; });
        }

        function kind() { return state.page === 'movies' ? 'movies' : 'shows'; }
        function pageMode() { return state.status[kind() + 'Mode']; }

        function renderStatus() {
            var s = state.status;
            var banner = el('banner');
            if (!s.configured) {
                banner.innerHTML = e(host === 'app' ? 'banner.welcomeApp' : 'banner.welcomePlugin') + ' <a href="#" data-goto="settings">' + e('banner.openSettings') + '</a>';
                banner.classList.remove('cl-hidden');
            } else if (s.notice) {
                banner.textContent = msg(s.notice);
                banner.classList.remove('cl-hidden');
            } else banner.classList.add('cl-hidden');
            renderProblems(s.problems || []);
            var mode = pageMode();
            el('deleteNow').classList.toggle('cl-hidden', mode !== 'Delete');
            el('modeNote').innerHTML = '<span class="cl-mode cl-mode-' + esc(mode) + '">' + e('modeFor.' + kind(), { mode: t('modeName.' + mode) }) + '</span> ' +
                e(mode === 'Delete' ? 'modeNote.delete' : 'modeNote.safe', { deleteNow: t('library.deleteNow'), preview: t('library.preview'), keep: t('keep.keep') });
        }

        function renderProblems(list) {
            var box = el('problems');
            box.classList.toggle('cl-hidden', !list.length);
            if (!list.length) { box.innerHTML = ''; return; }
            box.innerHTML = '<div class="cl-problems-head"><strong>' + e('problems.title') + infoTip('tip.problems') + '</strong> ' +
                '<button type="button" class="cl-btn cl-small" data-el="dismissProblems">' + e('problems.dismiss') + '</button></div><ul>' +
                list.slice(0, 10).map(function (p) {
                    var when = p.count > 1 ? t('problems.times', { count: p.count }) + ' ' + fmtDate(p.at) : fmtDate(p.at);
                    return '<li><span class="cl-muted cl-small">' + esc(when) + '</span> ' + esc(msg(p.message)) + '</li>';
                }).join('') + '</ul>';
            el('dismissProblems').addEventListener('click', function () {
                api('problems/clear', 'POST').then(loadStatus).catch(function (err) { box.insertAdjacentHTML('beforeend', '<span class="cl-error">' + esc(err.message) + '</span>'); });
            });
        }

        root.addEventListener('click', function (ev) {
            var g = ev.target.closest && ev.target.closest('[data-goto]');
            if (g) { ev.preventDefault(); show(g.getAttribute('data-goto')); if (opts.onNavigate) opts.onNavigate(g.getAttribute('data-goto')); }
        });

        // ------------------------------------------------------------ pages
        function show(page) {
            var pages = host === 'app' ? ['shows', 'movies', 'history', 'settings', 'logs'] : ['shows', 'movies', 'history', 'settings'];
            var parts = String(page || '').split('/');
            page = parts[0];
            if (pages.indexOf(page) < 0) page = 'shows';
            if (page === 'settings') state.sub = settingsSubs(host).indexOf(parts[1]) >= 0 ? parts[1] : (state.sub || 'connections');
            var wasSettings = state.page === 'settings';
            state.page = page;
            return ready.then(function () {
                all('.cl-page').forEach(function (p) {
                    var name = p.getAttribute('data-page');
                    p.classList.toggle('cl-hidden', !(name === page || (name === 'library' && (page === 'shows' || page === 'movies'))));
                });
                if (page === 'shows' || page === 'movies') {
                    el('libTitle').textContent = t('nav.' + page);
                    el('result').classList.add('cl-hidden');
                    renderStatus();
                    if (state.report) renderLibrary(); else loadReport();
                }
                if (page === 'history') loadHistory();
                if (page === 'logs') loadLogs();
                if (page === 'settings') {
                    showSub(state.sub);
                    if (!wasSettings || !state.settings) loadSettings();
                }
            });
        }

        function showSub(key) {
            all('.cl-sub').forEach(function (d) { d.classList.toggle('cl-hidden', d.getAttribute('data-sub') !== key); });
            all('[data-sub-link]').forEach(function (b) { b.classList.toggle('cl-active', b.getAttribute('data-sub-link') === key); });
            el('saveRow').classList.toggle('cl-hidden', key === 'backup');
            if (key === 'backup') loadBackups();
        }

        // ------------------------------------------------------------ dialogs
        // A small dialog in place of the browser's confirm: a title, paragraphs, optional extra content, Cancel and OK.
        function dialog(o) {
            return new Promise(function (resolve) {
                var opener = document.activeElement;
                var wrap = document.createElement('div');
                wrap.className = 'cl-modal-back';
                wrap.innerHTML = '<div class="cl-modal" role="dialog" aria-modal="true" aria-labelledby="cl-modal-title">' +
                    '<h3 id="cl-modal-title">' + esc(o.title) + '</h3>' +
                    (o.body || '').split('\n\n').filter(function (x) { return x; }).map(function (x) { return '<p>' + esc(x) + '</p>'; }).join('') +
                    (o.extra || '') +
                    '<div class="cl-modal-buttons"><button type="button" class="cl-btn" data-answer="cancel">' + e('dialog.cancel') + '</button> ' +
                    '<button type="button" class="cl-btn ' + (o.danger ? 'cl-danger' : 'cl-primary') + '" data-answer="ok">' + esc(o.ok) + '</button></div></div>';
                root.appendChild(wrap);
                var done = function (ok) {
                    var result = { ok: ok, el: wrap };
                    if (o.read) o.read(wrap, result);
                    wrap.remove();
                    document.removeEventListener('keydown', onKey);
                    // Back to where the user was, if that's still on the page.
                    if (opener && opener.focus && document.contains(opener)) opener.focus();
                    resolve(result);
                };
                // Escape cancels; Tab cycles inside the dialog so keyboard users can't end up behind it.
                var onKey = function (ev) {
                    if (ev.key === 'Escape') { done(false); return; }
                    if (ev.key !== 'Tab') return;
                    var f = [].slice.call(wrap.querySelectorAll('button, input, select, textarea, a[href], [tabindex]:not([tabindex="-1"])')).filter(function (x) { return !x.disabled; });
                    if (!f.length) return;
                    var first = f[0], last = f[f.length - 1];
                    if (!wrap.contains(document.activeElement)) { ev.preventDefault(); first.focus(); }
                    else if (ev.shiftKey && document.activeElement === first) { ev.preventDefault(); last.focus(); }
                    else if (!ev.shiftKey && document.activeElement === last) { ev.preventDefault(); first.focus(); }
                };
                document.addEventListener('keydown', onKey);
                wrap.addEventListener('click', function (ev) {
                    if (ev.target === wrap) { done(false); return; }
                    var a = ev.target.closest('[data-answer]');
                    if (a) done(a.getAttribute('data-answer') === 'ok');
                });
                wrap.querySelector('[data-answer="cancel"]').focus();
            });
        }

        // ------------------------------------------------------------ library
        function loadReport() {
            if (!state.status.configured) { el('summary').textContent = ''; el('list').innerHTML = ''; return Promise.resolve(); }
            el('summary').textContent = t('common.loading');
            return api('report').then(function (r) { state.report = r; renderLibrary(); })
                .catch(function (err) { el('summary').textContent = ''; el('list').innerHTML = '<div class="cl-warn">' + esc(err.message) + '</div>'; });
        }

        function flagLabel(f) { return t(f === 'MidEpisode' && state.page === 'movies' ? 'flag.MidMovie' : 'flag.' + f); }
        function reason(x) { return x.reasonMsg ? msg(x.reasonMsg) : x.reason; }

        function chip(u, counts) {
            var cls = 'cl-chip cl-st-' + u.status + (u.flags.length ? ' cl-flagged' : '');
            var text = esc(u.userName);
            if (u.status === 'Finished') text += ' ✓';
            else if (u.status === 'InProgress' && counts) text += ' ' + u.watched + '/' + u.total;
            if (u.flags.length) text += ' · ' + esc(u.flags.map(flagLabel).join(', '));
            var flagTips = u.flags.map(function (f) { return t(f === 'MidEpisode' && state.page === 'movies' ? 'flagTip.MidMovie' : 'flagTip.' + f); });
            var title = t('status.' + u.status) + (u.lastEpisode ? ' — ' + t('chip.last', { episode: u.lastEpisode }) : '') + (u.lastActivity ? ' ' + t('chip.on', { date: fmtDate(u.lastActivity) }) : '');
            if (flagTips.length) title += '\n' + flagTips.join('\n');
            return '<span class="' + cls + '" title="' + esc(title) + '">' + text + '</span>';
        }

        function chips(users, counts) {
            var c = users.filter(function (u) { return u.status !== 'NotStarted'; }).map(function (u) { return chip(u, counts); }).join('');
            return c || '<span class="cl-muted cl-small">' + e('chip.nobodyStarted') + '</span>';
        }

        function keepBtn(id, k, kept, keptBy, item) {
            var letGoBtn = '';
            if (item && k !== 'season' && keptBy === 'Root folder') {
                letGoBtn = '<button type="button" class="cl-letgo" data-id="' + esc(id) + '" data-name="' + esc(item.name) + '" data-letgo="true" title="' + e('letgo.title') + '">' + e('letgo.button') + '</button>';
            } else if (item && item.letGo && !kept) {
                return '<span class="cl-kept-by" title="' + e('letgo.activeTitle') + '">' + e('letgo.active') + '</span>' +
                    '<button type="button" class="cl-letgo" data-id="' + esc(id) + '" data-letgo="false" title="' + e('letgo.undoTitle') + '">' + e('letgo.undo') + '</button>' +
                    '<button type="button" class="cl-keep" data-id="' + esc(id) + '" data-kind="' + k + '" data-keep="true" title="' + e('keep.keepTitle') + '">' + e('keep.keep') + '</button>';
            }

            var external = kept && keptBy && keptBy !== 'Clearr' && keptBy !== 'Sonarr tag' && keptBy !== 'Radarr tag';
            var named = /^(Sonarr|Radarr) tag (.+)$/.exec(keptBy || '');
            var by = !keptBy ? '' : has('keptBy.' + keptBy) ? t('keptBy.' + keptBy) : named ? t('keptBy.arrTagNamed', { app: named[1], tag: named[2] }) : keptBy;
            // Kept by something outside Clearr (a root folder, a favourite, another tag): say so, and still allow a Keep of
            // its own, so it stays kept if that changes.
            if (external) {
                var why = keptBy === 'Favourite' ? t('keep.favourite') : keptBy === 'Root folder' ? t('keep.rootFolder') : t('keep.external', { by: by });
                return '<span class="cl-kept-by" title="' + esc(why) + '">' + e('keep.keptBy', { by: by }) + '</span>' + letGoBtn +
                    '<button type="button" class="cl-keep" data-id="' + esc(id) + '" data-kind="' + k + '" data-keep="true" title="' + e('keep.alsoKeepTitle', { why: why }) + '">' + e('keep.keep') + '</button>';
            }

            return '<button type="button" class="cl-keep' + (kept ? ' cl-on' : '') + '" data-id="' + esc(id) + '" data-kind="' + k + '" data-keep="' + (!kept) + '"' +
                ' title="' + (kept ? e('keep.keptTitle', { by: by }) : e('keep.keepTitle')) + '"' +
                '>' + (kept ? e('keep.kept') + ' ✓' : e('keep.keep')) + '</button>';
        }

        function matches(item, users, eligibleAny, flaggedAny, filter, q) {
            if (q && item.name.toLowerCase().indexOf(q) < 0) return false;
            var started = users.some(function (u) { return u.status !== 'NotStarted'; });
            switch (filter) {
                case 'ready': return eligibleAny;
                case 'flagged': return flaggedAny;
                case 'watching': return users.some(function (u) { return u.status === 'InProgress' && !u.flags.length; });
                case 'untouched': return !started;
                case 'kept': return item.kept || (item.seasons || []).some(function (x) { return x.kept; });
                case 'unmanaged': return !item.managed;
                default: return true;
            }
        }

        function renderLibrary() {
            var r = state.report, shows = state.page === 'shows';
            var filter = el('filter').value, q = el('search').value.trim().toLowerCase();
            el('filter').options[6].textContent = t(shows ? 'filter.unmanagedShows' : 'filter.unmanagedMovies');

            el('warnings').innerHTML = r.warnings.map(function (w) { return '<div class="cl-warn">' + esc(w) + '</div>'; }).join('') +
                (shows && !r.sonarrConnected && !r.directDelete ? '<div class="cl-warn">' + e('library.noSonarr') + '</div>' : '') +
                (!shows && !r.radarrConnected && !r.directDelete ? '<div class="cl-warn">' + e('library.noRadarr') + '</div>' : '');

            var html, users = r.trackedUsers.join(', ');
            if (shows) {
                var readyShows = r.shows.filter(function (s) { return s.eligible; }).length;
                var readySeasons = r.shows.reduce(function (n, s) { return n + (s.eligible ? 0 : s.seasons.filter(function (x) { return x.eligible; }).length); }, 0);
                el('summary').textContent = t('library.summaryShows', { count: r.shows.length, users: users, shows: readyShows, seasons: readySeasons });
                html = r.shows.filter(function (s) {
                    var flagged = s.users.some(function (u) { return u.flags.length; }) || s.seasons.some(function (x) { return x.users.some(function (u) { return u.flags.length; }); });
                    return matches(s, s.users, s.eligible || s.seasons.some(function (x) { return x.eligible; }), flagged, filter, q);
                }).map(showCard).join('');
            } else {
                var ready = r.movies.filter(function (m) { return m.eligible; }).length;
                el('summary').textContent = t('library.summaryMovies', { count: r.movies.length, users: users, ready: ready });
                html = r.movies.filter(function (m) {
                    return matches(m, m.users, m.eligible, m.users.some(function (u) { return u.flags.length; }), filter, q);
                }).map(movieCard).join('');
            }

            renderLeaving(r, shows);
            el('list').innerHTML = html || '<p class="cl-muted">' + e('library.nothingMatches') + '</p>';
            bindList();
        }

        // What's on its way out on this page, soonest first: shown while there's a grace period, so it can be kept in time.
        function renderLeaving(r, shows) {
            var box = el('leaving');
            var items = (r.leaving || []).filter(function (x) { return shows ? x.kind !== 'Movie' : x.kind === 'Movie'; });
            if (!r.graceDays || !items.length) { box.innerHTML = ''; return; }
            box.innerHTML = '<div class="cl-leaving"><h2>' + e('leaving.title') + ' <span class="cl-muted">(' + items.length + ')</span>' + infoTip('tip.leaving') + '</h2>' +
                '<table class="cl-table"><tbody>' + items.map(function (x) {
                    var title = x.kind === 'Movie' && x.year ? x.title + ' (' + x.year + ')' : x.title;
                    var when = x.held ? t('leaving.needsOk') : x.until ? t('leaving.after', { date: x.until }) : t('leaving.next');
                    var why = x.held || x.reason;
                    return '<tr' + (x.held ? ' class="cl-leaving-held"' : '') + '><td class="cl-leaving-when">' + esc(when) + '</td><td>' + esc(what({ kind: x.kind, title: title, seasonName: x.seasonName })) + '</td>' +
                        '<td class="cl-reason">' + esc(why ? msg(why) : '') + '</td>' +
                        '<td><button type="button" class="cl-keep" data-id="' + esc(x.id) + '" data-kind="' + x.kind.toLowerCase() + '" data-keep="true" title="' + e('keep.keepTitle') + '">' + e('keep.keep') + '</button></td></tr>';
                }).join('') + '</tbody></table></div>';
        }

        function viaPill(item, arr) {
            if (item.via === 'Jellyfin') return '<span class="cl-pill cl-pill-unmanaged" title="' + e('pill.viaJellyfinTitle', { arr: arr }) + '">' + e('pill.viaJellyfin') + '</span>';
            if (!item.managed) return '<span class="cl-pill cl-pill-unmanaged" title="' + e('pill.notInArrTitle', { arr: arr }) + '">' + e('pill.notInArr', { arr: arr }) + '</span>';
            return '';
        }

        function requested(list) {
            if (!list || !list.length) return '';
            return '<div class="cl-muted cl-small cl-requested">' + e('requested.by') + ' ' + list.map(function (q) {
                return esc(q.name) + (q.finished ? ' <span class="cl-ok" title="' + e('requested.finished') + '">✓</span>' : '');
            }).join(', ') + '</div>';
        }

        function showCard(s) {
            var readySeasons = s.seasons.filter(function (x) { return x.eligible; }).length;
            var pill = s.eligible ? '<span class="cl-pill cl-pill-ready">' + e('pill.showReady') + '</span>'
                : readySeasons ? '<span class="cl-pill cl-pill-partial">' + e(readySeasons > 1 ? 'pill.seasonsReady' : 'pill.seasonReady', { count: readySeasons }) + '</span>' : '';
            var rows = s.seasons.map(function (x) {
                return '<tr><td>' + esc(x.name) + '<div class="cl-muted cl-small">' + e('library.episodes', { count: x.episodeCount }) + '</div>' + requested(x.requestedBy) + '</td>' +
                    '<td><div class="cl-chips">' + chips(x.users, true) + '</div></td>' +
                    '<td class="cl-reason' + (x.eligible ? ' cl-ok' : '') + '">' + (x.eligible ? '✓ ' : '') + esc(reason(x)) + '</td>' +
                    '<td>' + (s.kept ? '<span class="cl-muted cl-small">' + e('keep.showKept') + '</span>' : keepBtn(x.seasonId, 'season', x.kept, x.keptBy)) + '</td></tr>';
            }).join('');
            return '<div class="cl-card' + (state.open[s.showId] ? ' cl-open' : '') + '" data-id="' + esc(s.showId) + '">' +
                '<div class="cl-card-head"><div class="cl-name">' + esc(s.name) + '<span class="cl-sub">' + esc(!s.status ? t('showStatus.unknown') : has('showStatus.' + s.status) ? t('showStatus.' + s.status) : s.status) + ' · ' + e('library.episodes', { count: s.episodeCount }) + '</span>' + requested(s.requestedBy) + '</div>' +
                '<div class="cl-chips">' + chips(s.users, true) + '</div>' + viaPill(s, 'Sonarr') + pill + keepBtn(s.showId, 'show', s.kept, s.keptBy, s) + '</div>' +
                '<div class="cl-card-body"><p class="cl-reason' + (s.eligible ? ' cl-ok' : '') + '"><b>' + e('library.wholeShow') + '</b> ' + esc(reason(s)) + '</p>' +
                '<table class="cl-table"><thead><tr><th>' + e('library.season') + '</th><th>' + e('library.viewers') + '</th><th>' + e('library.cleanup') + '</th><th></th></tr></thead><tbody>' + rows + '</tbody></table></div></div>';
        }

        function movieCard(m) {
            var pill = m.eligible ? '<span class="cl-pill cl-pill-ready">' + e('pill.ready') + '</span>' : '';
            return '<div class="cl-card' + (state.open[m.movieId] ? ' cl-open' : '') + '" data-id="' + esc(m.movieId) + '">' +
                '<div class="cl-card-head"><div class="cl-name">' + esc(m.name) + (m.year ? '<span class="cl-sub">' + esc(m.year) + '</span>' : '') + requested(m.requestedBy) + '</div>' +
                '<div class="cl-chips">' + chips(m.users, false) + '</div>' + viaPill(m, 'Radarr') + pill + keepBtn(m.movieId, 'movie', m.kept, m.keptBy, m) + '</div>' +
                '<div class="cl-card-body"><p class="cl-reason' + (m.eligible ? ' cl-ok' : '') + '">' + (m.eligible ? '✓ ' : '') + esc(reason(m)) + '</p></div></div>';
        }

        // The Let go confirmation, with a way to stop asking until the page is closed, or for good (undo in Settings).
        function confirmLetGo(name) {
            return dialog({
                title: t('letgo.dialogTitle', { name: name }),
                body: t('letgo.dialogBody'),
                ok: t('letgo.button'),
                danger: true,
                extra: '<fieldset class="cl-modal-skip"><legend>' + e('letgo.askLegend') + '</legend>' +
                    '<label class="cl-check"><input type="radio" name="cl-letgo-skip" value="" checked> ' + e('letgo.askAlways') + '</label>' +
                    '<label class="cl-check"><input type="radio" name="cl-letgo-skip" value="session"> ' + e('letgo.askSession') + '</label>' +
                    '<label class="cl-check"><input type="radio" name="cl-letgo-skip" value="always"> ' + e('letgo.askNever') + '</label></fieldset>',
                read: function (w, r) { var picked = w.querySelector('input[name="cl-letgo-skip"]:checked'); r.skip = r.ok && picked ? picked.value : ''; }
            });
        }

        function bindList() {
            all('[data-el="list"] .cl-keep, [data-el="leaving"] .cl-keep').forEach(function (b) {
                b.addEventListener('click', function (ev) {
                    ev.stopPropagation();
                    b.disabled = true;
                    api('keep', 'POST', { id: b.getAttribute('data-id'), kind: b.getAttribute('data-kind'), keep: b.getAttribute('data-keep') === 'true' })
                        .then(function () { return loadReport(); })
                        .catch(function (err) { b.disabled = false; alert(err.message); });
                });
            });
            all('[data-el="list"] .cl-letgo').forEach(function (b) {
                b.addEventListener('click', function (ev) {
                    ev.stopPropagation();
                    var letGo = b.getAttribute('data-letgo') === 'true';
                    var ask = letGo && state.status.confirmLetGo !== false && !state.skipLetGoConfirm;
                    (ask ? confirmLetGo(b.getAttribute('data-name')) : Promise.resolve({ ok: true })).then(function (answer) {
                        if (!answer.ok) return null;
                        if (answer.skip === 'session') state.skipLetGoConfirm = true;
                        b.disabled = true;
                        return api('letgo', 'POST', { id: b.getAttribute('data-id'), letGo: letGo, dontAskAgain: answer.skip === 'always' })
                            .then(function () { return answer.skip === 'always' ? loadStatus().then(loadReport) : loadReport(); });
                    }).catch(function (err) { b.disabled = false; alert(err.message); });
                });
            });
            all('[data-el="list"] .cl-card-head').forEach(function (h) {
                h.addEventListener('click', function () {
                    var c = h.parentNode; c.classList.toggle('cl-open'); state.open[c.getAttribute('data-id')] = c.classList.contains('cl-open');
                });
            });
        }

        function what(a) { return a.title + (a.kind === 'Season' ? ' – ' + a.seasonName : a.kind === 'Show' ? ' ' + t('line.wholeShow') : ''); }
        function line(a) { return esc(what(a)) + ' · ' + fmtSize(a.bytes); }
        function detail(a) { return a.parts && a.parts.length ? a.parts.map(msg).join(' · ') : a.detail; }
        function actionLabel(a) { return t('action.' + a.action); }

        function showResult(res) {
            var box = el('result');
            box.classList.remove('cl-hidden');
            if (res.error) { box.innerHTML = '<div class="cl-error">' + esc(res.errorMsg ? msg(res.errorMsg) : res.error) + '</div>'; return; }
            var main = res.actions.filter(function (a) { return a.action === 'WouldDelete' || a.action === 'Deleted' || a.action === 'Failed'; });
            var skipped = res.actions.filter(function (a) { return a.action === 'Skipped'; });
            if (!main.length && !skipped.length) { box.textContent = t('result.nothing'); return; }
            box.innerHTML = '<b>' + e(res.dryRun ? 'result.wouldRemove' : 'result.result', { count: main.length, size: fmtSize(res.totalBytes) }) + '</b><ul>' +
                main.map(function (a) { return '<li>' + (res.dryRun ? '' : '<b class="cl-a-' + esc(a.action) + '">' + esc(actionLabel(a)) + '</b> ') + line(a) + ' <span class="cl-muted cl-small">' + esc(detail(a)) + '</span></li>'; }).join('') + '</ul>' +
                (skipped.length ? '<div class="cl-muted cl-small">' + e('result.heldBack', { count: skipped.length }) + '</div><ul class="cl-muted cl-small">' + skipped.map(function (a) { return '<li>' + line(a) + ' — ' + esc(detail(a)) + '</li>'; }).join('') + '</ul>' : '');
        }

        function wire() {
            el('filter').addEventListener('change', renderLibrary);
            el('search').addEventListener('input', renderLibrary);
            el('refresh').addEventListener('click', function () { loadStatus().then(loadReport); });
            el('preview').addEventListener('click', function () {
                var b = this; b.disabled = true;
                api('cleanup?dryRun=true&confirmed=true&scope=' + kind(), 'POST').then(showResult).catch(function (err) { showResult(err.body || { error: err.message }); }).then(function () { b.disabled = false; });
            });
            el('deleteNow').addEventListener('click', function () {
                if (pageMode() !== 'Delete') return;
                var b = this, scope = kind(); b.disabled = true;
                api('cleanup?dryRun=true&confirmed=true&scope=' + scope, 'POST').then(function (p) {
                    showResult(p);
                    var items = p.actions.filter(function (a) { return a.action === 'WouldDelete'; });
                    if (!items.length) return null;
                    var list = items.slice(0, 25).map(function (a) { return '• ' + what(a) + ' · ' + fmtSize(a.bytes); }).join('\n');
                    if (items.length > 25) list += '\n' + t('confirm.more', { count: items.length - 25 });
                    if (!confirm(t('confirm.title', { count: items.length, size: fmtSize(p.totalBytes) }) + '\n\n' + list + '\n\n' + t('confirm.cannotUndo'))) return null;
                    return api('cleanup?dryRun=false&confirmed=true&scope=' + scope, 'POST').then(function (res) { showResult(res); return loadReport(); });
                }).catch(function (err) { showResult(err.body || { error: err.message }); }).then(function () { b.disabled = false; });
            });

            if (host === 'app') el('refreshLogs').addEventListener('click', loadLogs);

            all('.cl-test').forEach(function (b) {
                b.addEventListener('click', function () {
                    var svc = b.getAttribute('data-test'), out = b.nextElementSibling;
                    out.textContent = t('settings.testing'); out.className = 'cl-test-result';
                    api('test/' + svc, 'POST', { url: form.elements[svc + '.url'].value.trim(), apiKey: form.elements[svc + '.apiKey'].value.trim() })
                        .then(function (r) { out.textContent = r.message; out.className = 'cl-test-result ' + (r.ok ? 'cl-ok' : 'cl-error'); })
                        .catch(function (err) { out.textContent = err.message; out.className = 'cl-test-result cl-error'; });
                });
            });

            if (host === 'app') {
                el('checkCert').addEventListener('click', function () {
                    var out = el('certResult'); out.textContent = t('https.checking'); out.className = 'cl-test-result';
                    api('https/check', 'POST', {
                        enabled: true, port: parseInt(form.elements['https.port'].value, 10) || 8586,
                        certificatePath: form.elements['https.certificatePath'].value.trim(), keyPath: form.elements['https.keyPath'].value.trim(),
                        certificatePassword: form.elements['https.certificatePassword'].value
                    }).then(function (r) { out.textContent = r.message; out.className = 'cl-test-result ' + (r.ok ? 'cl-ok' : 'cl-error'); })
                      .catch(function (err) { out.textContent = err.message; out.className = 'cl-test-result cl-error'; });
                });
                el('restart').addEventListener('click', function () {
                    var b = this; b.disabled = true; b.textContent = t('https.restarting');
                    api('restart', 'POST').catch(function () {}).then(function () {
                        var tries = 0;
                        (function wait() {
                            setTimeout(function () {
                                fetch('ping', { cache: 'no-store' }).then(function (r) { if (r.ok) location.reload(); else throw 0; })
                                    .catch(function () { if (++tries < 60) wait(); else b.textContent = t('https.didntComeBack'); });
                            }, 1500);
                        })();
                    });
                });
            }

            el('testNotify').addEventListener('click', function () {
                var out = el('notifyResult');
                out.textContent = t('settings.testing'); out.className = 'cl-test-result';
                var n = {};
                all('[name^="notifications."]').forEach(function (f) { n[f.name.slice(14)] = f.type === 'checkbox' ? f.checked : f.value.trim(); });
                api('notifications/test', 'POST', n).then(function (r) {
                    var bad = r.results.filter(function (x) { return x.error; });
                    out.textContent = r.results.map(function (x) { return x.target + ': ' + (x.error ? x.error : t('notify.sent')); }).join(' · ');
                    out.className = 'cl-test-result ' + (bad.length ? 'cl-error' : 'cl-ok');
                }).catch(function (err) { out.textContent = err.body && err.body.error === 'No notification target is set.' ? t('notify.noTarget') : err.message; out.className = 'cl-test-result cl-error'; });
            });

            setupTagBoxes();

            // Sub-page menu (in the app the sidebar lists the sub-pages, so this one only shows on narrow screens).
            if (opts.subNav === 'sidebar') el('subnav').classList.add('cl-subnav-sidebar');
            all('[data-sub-link]').forEach(function (b) {
                b.addEventListener('click', function () {
                    var target = 'settings/' + b.getAttribute('data-sub-link');
                    if (opts.onNavigate) opts.onNavigate(target); else show(target);
                });
            });

            // Reset a sub-page to its defaults: fills the fields in; Save keeps them (after a backup), leaving the page discards them.
            all('[data-reset]').forEach(function (b) {
                b.addEventListener('click', function () {
                    var key = b.getAttribute('data-reset');
                    dialog({ title: t('reset.title', { page: t('sub.' + key) }), body: t('reset.body'), ok: t('settings.resetDefaults'), danger: true }).then(function (r) {
                        if (!r.ok) return null;
                        return api('settings/defaults').then(function (d) {
                            var page = root.querySelector('.cl-sub[data-sub="' + key + '"]');
                            Array.prototype.forEach.call(page.querySelectorAll('[name]'), function (f) {
                                var v = getPath(d, f.name);
                                if (f.type === 'checkbox') f.checked = !!v; else f.value = v == null ? '' : v;
                            });
                            if (key === 'viewers') { state.excluded = []; renderUsers(); }
                            if (key === 'keeping') { state.resetExceptions = true; loadRoots([]); }
                            state.backupFirst = true;
                            var out = el('saveMsg');
                            out.textContent = t('reset.filled'); out.className = 'cl-warn-text';
                        });
                    }).catch(function (err) { alert(err.message); });
                });
            });

            el('backupNow').addEventListener('click', function () {
                var m = el('backupsMsg');
                api('backups', 'POST').then(function () { m.textContent = t('backups.made'); m.className = 'cl-test-result cl-ok'; return loadBackups(); })
                    .catch(function (err) { m.textContent = err.message; m.className = 'cl-test-result cl-error'; });
            });

            el('exportBackup').addEventListener('click', function () {
                api('backup').then(function (data) {
                    var blob = new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' });
                    var a = document.createElement('a');
                    a.href = URL.createObjectURL(blob);
                    a.download = 'clearr-backup-' + new Date().toISOString().slice(0, 10) + '.json';
                    document.body.appendChild(a); a.click(); a.remove();
                    setTimeout(function () { URL.revokeObjectURL(a.href); }, 1000);
                }).catch(function (err) { var m = el('backupMsg'); m.textContent = err.message; m.className = 'cl-test-result cl-error'; });
            });
            el('importBackup').addEventListener('click', function () { el('backupFile').click(); });
            el('backupFile').addEventListener('change', function () {
                var file = this.files && this.files[0];
                var m = el('backupMsg');
                this.value = '';
                if (!file) return;
                if (!confirm(t('backup.confirm'))) return;
                file.text().then(function (text) {
                    var data;
                    try { data = JSON.parse(text); } catch (x) { throw new Error(t('backup.notBackup'), { cause: x }); }
                    return api('backup/restore', 'POST', data);
                }).then(function () {
                    m.textContent = t('backup.restored'); m.className = 'cl-test-result cl-ok';
                    state.report = null;
                    return loadStatus().then(loadSettings);
                }).catch(function (err) {
                    var b = err.body && err.body.error;
                    m.textContent = t('backup.failed') + ' ' + (b === "This isn't a Clearr backup file." ? t('backup.notBackup') : (b || err.message));
                    m.className = 'cl-test-result cl-error';
                });
            });

            form.addEventListener('submit', function (ev) {
                ev.preventDefault();
                var s = JSON.parse(JSON.stringify(state.settings || {}));
                all('[name]').forEach(function (f) {
                    var v = f.type === 'checkbox' ? f.checked : f.type === 'number' ? (parseInt(f.value, 10) || 0) : f.value.trim();
                    setPath(s, f.name, v);
                });
                s.excludedUserIds = (state.excluded || []).slice();
                s.excludedRootFolders = all('.cl-root:checked').map(function (x) { return x.value; });
                if (state.resetExceptions) s.rootFolderExceptions = [];
                var body = { settings: s, backupFirst: !!state.backupFirst };
                if (host === 'app') { body.newPassword = el('newPassword').value; body.clearPassword = el('clearPassword').checked; }
                var out = el('saveMsg');
                var languageChanged = (state.settings || {}).language !== s.language;
                api('settings', 'PUT', body).then(function () {
                    state.backupFirst = false; state.resetExceptions = false;
                    if (languageChanged) { location.reload(); return null; }
                    out.textContent = t('settings.saved'); out.className = 'cl-ok';
                    setTimeout(function () { out.textContent = ''; }, 3000);
                    state.report = null;
                    return loadStatus().then(loadSettings);
                }).catch(function (err) { out.textContent = err.message; out.className = 'cl-error'; });
            });
        }

        // ------------------------------------------------------------ statistics
        function renderStats(list) {
            var deleted = list.filter(function (h) { return h.action === 'Deleted'; });
            if (!deleted.length) { el('stats').innerHTML = ''; return; }
            var total = deleted.reduce(function (n, h) { return n + (h.bytes || 0); }, 0);
            var months = [];
            var now = new Date();
            for (var i = 11; i >= 0; i--) {
                var d = new Date(now.getFullYear(), now.getMonth() - i, 1);
                months.push({ key: d.getFullYear() + '-' + d.getMonth(), label: d.toLocaleDateString(current, { month: 'short', year: '2-digit' }), items: 0, bytes: 0 });
            }
            deleted.forEach(function (h) {
                var d = new Date(h.date);
                var m = months.filter(function (x) { return x.key === d.getFullYear() + '-' + d.getMonth(); })[0];
                if (m) { m.items++; m.bytes += h.bytes || 0; }
            });
            var max = Math.max.apply(null, months.map(function (m) { return m.bytes; }).concat([1]));
            el('stats').innerHTML = '<h2>' + e('stats.title') + '</h2>' +
                '<p>' + e('stats.total', { count: deleted.length, size: fmtSize(total) }) + '</p>' +
                '<table class="cl-table cl-stats"><thead><tr><th>' + e('stats.month') + '</th><th>' + e('stats.removed') + '</th><th>' + e('history.size') + '</th><th></th></tr></thead><tbody>' +
                months.map(function (m) {
                    return '<tr><td>' + esc(m.label) + '</td><td>' + (m.items || '') + '</td><td>' + (m.bytes ? fmtSize(m.bytes) : '') + '</td>' +
                        '<td class="cl-bar-cell"><span class="cl-bar" style="width:' + Math.round(100 * m.bytes / max) + '%"></span></td></tr>';
                }).join('') + '</tbody></table>' +
                '<h3>' + e('stats.dropped') + '</h3><div data-el="dropped"><span class="cl-muted cl-small">' + e('settings.loadingUsers') + '</span></div>';
            var drawDropped = function (r) {
                var rows = r.shows.concat(r.movies.map(function (m) { return { name: m.name + (m.year ? ' (' + m.year + ')' : ''), users: m.users }; }))
                    .map(function (x) { return { name: x.name, n: x.users.filter(function (u) { return u.flags.length; }).length }; })
                    .filter(function (x) { return x.n > 0; })
                    .sort(function (a, b) { return b.n - a.n || a.name.localeCompare(b.name); })
                    .slice(0, 10);
                var asked = {};
                r.shows.concat(r.movies).forEach(function (x) {
                    (x.requestedBy || []).forEach(function (q) {
                        var a = asked[q.name] || (asked[q.name] = { count: 0, finished: 0 });
                        a.count++;
                        if (q.finished) a.finished++;
                    });
                });
                var askers = Object.keys(asked).sort(function (a, b) { return asked[b].count - asked[a].count || a.localeCompare(b); });
                var reqHtml = askers.length ? '<h3>' + e('stats.requests') + '</h3><ul>' + askers.slice(0, 15).map(function (n) {
                    return '<li>' + e('stats.requestsLine', { name: n, count: asked[n].count, finished: asked[n].finished }) + '</li>';
                }).join('') + '</ul>' : '';
                el('dropped').innerHTML = (rows.length
                    ? '<table class="cl-table"><tbody>' + rows.map(function (x) { return '<tr><td>' + esc(x.name) + '</td><td>' + e('stats.droppedBy', { count: x.n }) + '</td></tr>'; }).join('') + '</tbody></table>'
                    : '<p class="cl-muted">' + e('stats.droppedNone') + '</p>') + reqHtml;
            };
            if (state.report) drawDropped(state.report);
            else api('report').then(function (r) { state.report = r; drawDropped(r); }).catch(function (err) { el('dropped').textContent = err.message; });
        }

        // ------------------------------------------------------------ history
        function loadHistory() {
            api('history').then(function (list) {
                renderStats(list);
                if (!list.length) { el('history').innerHTML = '<p class="cl-muted">' + e('history.empty') + '</p>'; return; }
                el('history').innerHTML = '<table class="cl-table"><thead><tr><th>' + e('history.when') + '</th><th>' + e('history.action') + '</th><th>' + e('history.what') + '</th><th>' + e('history.size') + '</th><th>' + e('history.detail') + '</th></tr></thead><tbody>' +
                    list.map(function (h) {
                        var label = h.action === 'WouldDelete' ? t('action.WouldDeleteHistory') : actionLabel(h);
                        return '<tr><td>' + esc(fmtDate(h.date)) + '</td><td class="cl-a-' + esc(h.action) + '">' + esc(label) + '</td><td>' + esc(what(h)) + '</td><td>' + (h.bytes ? fmtSize(h.bytes) : '') + '</td><td class="cl-reason">' + esc(detail(h)) + '</td></tr>';
                    }).join('') + '</tbody></table>';
            }).catch(function (err) { el('history').textContent = err.message; });
        }

        // ------------------------------------------------------------ logs (app only)
        function loadLogs() {
            api('logs?lines=1000').then(function (r) {
                el('logFiles').innerHTML = r.files.length ? e('logs.download') + ' ' + r.files.map(function (f) {
                    return '<a href="api/logs/' + encodeURIComponent(f.name) + '" download>' + esc(f.name) + '</a> (' + fmtSize(f.size) + ')';
                }).join(' · ') : '';
                el('log').innerHTML = r.lines.length ? r.lines.map(function (l) {
                    var p = l.split('|');
                    if (p.length < 4) return '<div class="cl-log-more">' + esc(l) + '</div>';
                    return '<div class="cl-log-' + esc(p[1]) + '"><span class="cl-log-time">' + esc(p[0]) + '</span> <b>' + esc(p[1]) + '</b> <span class="cl-muted">' + esc(p[2]) + '</span> ' + esc(p.slice(3).join('|')) + '</div>';
                }).join('') : '<p class="cl-muted">' + e('logs.empty') + '</p>';
            }).catch(function (err) { el('log').textContent = err.message; });
        }

        // ------------------------------------------------------------ settings
        function getPath(o, p) { return p.split('.').reduce(function (a, k) { return a == null ? a : a[k]; }, o); }
        function setPath(o, p, v) { var ks = p.split('.'); var last = ks.pop(); ks.forEach(function (k) { o = o[k] = o[k] || {}; }); o[last] = v; }

        // ------------------------------------------------------------ backups
        function download(name, data) {
            var blob = new Blob([typeof data === 'string' ? data : JSON.stringify(data, null, 2)], { type: 'application/json' });
            var a = document.createElement('a');
            a.href = URL.createObjectURL(blob);
            a.download = name;
            document.body.appendChild(a); a.click(); a.remove();
            setTimeout(function () { URL.revokeObjectURL(a.href); }, 1000);
        }

        function loadBackups() {
            var box = el('backupList');
            return api('backups').then(function (list) {
                if (!list.length) { box.innerHTML = '<p class="cl-muted">' + e('backups.none') + '</p>'; return; }
                box.innerHTML = '<table class="cl-table cl-backups"><thead><tr><th>' + e('backups.when') + '</th><th>' + e('backups.kind') + '</th><th>' + e('history.size') + '</th><th></th></tr></thead><tbody>' +
                    list.map(function (b) {
                        return '<tr><td>' + esc(fmtDate(b.created)) + '</td><td>' + e('backups.kind.' + b.kind) + '</td><td>' + Math.max(1, Math.round(b.size / 1024)) + ' KB</td>' +
                            '<td class="cl-backup-actions"><button type="button" class="cl-btn cl-small" data-backup-restore="' + esc(b.name) + '">' + e('backups.restore') + '</button> ' +
                            '<button type="button" class="cl-btn cl-small" data-backup-download="' + esc(b.name) + '">' + e('backups.download') + '</button> ' +
                            '<button type="button" class="cl-btn cl-small" data-backup-delete="' + esc(b.name) + '">' + e('backups.delete') + '</button></td></tr>';
                    }).join('') + '</tbody></table>';
                Array.prototype.forEach.call(box.querySelectorAll('[data-backup-download]'), function (b) {
                    b.addEventListener('click', function () {
                        var name = b.getAttribute('data-backup-download');
                        api('backups/' + encodeURIComponent(name)).then(function (data) { download(name, data); }).catch(function (err) { alert(err.message); });
                    });
                });
                Array.prototype.forEach.call(box.querySelectorAll('[data-backup-restore]'), function (b) {
                    b.addEventListener('click', function () {
                        var name = b.getAttribute('data-backup-restore');
                        var row = list.filter(function (x) { return x.name === name; })[0];
                        dialog({ title: t('backups.restoreTitle', { when: fmtDate(row.created) }), body: t('backups.restoreBody'), ok: t('backups.restore'), danger: true }).then(function (r) {
                            if (!r.ok) return null;
                            var m = el('backupsMsg');
                            return api('backups/' + encodeURIComponent(name) + '/restore', 'POST').then(function () {
                                m.textContent = t('backup.restored'); m.className = 'cl-test-result cl-ok';
                                state.report = null;
                                return loadStatus().then(loadSettings).then(loadBackups);
                            }).catch(function (err) { m.textContent = err.message; m.className = 'cl-test-result cl-error'; });
                        });
                    });
                });
                Array.prototype.forEach.call(box.querySelectorAll('[data-backup-delete]'), function (b) {
                    b.addEventListener('click', function () {
                        var name = b.getAttribute('data-backup-delete');
                        dialog({ title: t('backups.deleteTitle'), body: '', ok: t('backups.delete'), danger: true }).then(function (r) {
                            if (!r.ok) return null;
                            return api('backups/' + encodeURIComponent(name), 'DELETE').then(loadBackups);
                        }).catch(function (err) { alert(err.message); });
                    });
                });
            }).catch(function (err) { box.innerHTML = '<p class="cl-error">' + esc(err.message) + '</p>'; });
        }

        function loadSettings() {
            api('settings').then(function (r) {
                var s = r.settings;
                state.settings = s;
                all('[name]').forEach(function (f) {
                    var v = getPath(s, f.name);
                    if (f.type === 'checkbox') f.checked = !!v; else f.value = v == null ? '' : v;
                });
                if (host === 'app') {
                    el('apiKey').value = r.apiKey || '';
                    el('pwState').textContent = t(r.hasPassword ? 'settings.passwordSet' : 'settings.noPassword');
                    el('clearPwRow').classList.toggle('cl-hidden', !r.hasPassword);
                    el('newPassword').value = ''; el('clearPassword').checked = false;
                    renderHttps();
                }
                loadUsers(s.excludedUserIds || []);
                loadRoots(s.excludedRootFolders || []);
                loadTags();
            });
        }

        // Tag suggestions from Sonarr and Radarr, shown under the tag fields while typing.
        function loadTags() {
            api('tags').then(function (r) {
                var seen = {};
                state.tags = (r.sonarr || []).map(function (x) { return { tag: x, from: 'Sonarr' }; })
                    .concat((r.radarr || []).map(function (x) { return { tag: x, from: 'Radarr' }; }))
                    .filter(function (x) { var k = x.tag.toLowerCase(); if (seen[k]) { seen[k].from = 'Sonarr, Radarr'; return false; } seen[k] = x; return true; })
                    .sort(function (a, b) { return a.tag.localeCompare(b.tag); });
            }).catch(function () { state.tags = []; });
        }

        function setupTagBoxes() {
            all('.cl-tagbox').forEach(function (input) {
                var box = document.createElement('div');
                box.className = 'cl-suggest cl-hidden';
                input.parentNode.insertBefore(box, input.nextSibling);
                var multi = input.getAttribute('data-multi') === '1';
                var current = function () {
                    var parts = input.value.split(',');
                    return { parts: parts, last: multi ? parts[parts.length - 1].trim() : input.value.trim() };
                };
                var choose = function (tag) {
                    if (multi) {
                        var parts = current().parts.slice(0, -1).map(function (p) { return p.trim(); }).filter(function (p) { return p; });
                        parts.push(tag);
                        input.value = parts.join(', ');
                    } else input.value = tag;
                    box.classList.add('cl-hidden');
                    input.focus();
                };
                var show = function () {
                    var c = current();
                    var taken = c.parts.slice(0, -1).map(function (p) { return p.trim().toLowerCase(); });
                    var q = c.last.toLowerCase();
                    var hits = (state.tags || []).filter(function (x) {
                        var k = x.tag.toLowerCase();
                        return k.indexOf(q) >= 0 && taken.indexOf(k) < 0 && k !== q;
                    }).slice(0, 8);
                    box.innerHTML = hits.map(function (x) {
                        return '<button type="button" class="cl-suggest-item" data-tag="' + esc(x.tag) + '">' + esc(x.tag) + ' <span class="cl-muted cl-small">' + esc(x.from) + '</span></button>';
                    }).join('');
                    box.classList.toggle('cl-hidden', !hits.length);
                };
                input.addEventListener('input', show);
                input.addEventListener('focus', show);
                input.addEventListener('blur', function () { setTimeout(function () { box.classList.add('cl-hidden'); }, 150); });
                input.addEventListener('keydown', function (ev) {
                    if (ev.key === 'Escape') box.classList.add('cl-hidden');
                    if (ev.key === 'Enter' && !box.classList.contains('cl-hidden')) {
                        var first = box.querySelector('.cl-suggest-item');
                        if (first) { ev.preventDefault(); choose(first.getAttribute('data-tag')); }
                    }
                });
                box.addEventListener('mousedown', function (ev) {
                    var b = ev.target.closest('.cl-suggest-item');
                    if (b) { ev.preventDefault(); choose(b.getAttribute('data-tag')); }
                });
            });
        }

        function loadRoots(excluded) {
            var norm = function (p) { return p.length > 1 ? p.replace(/[\\/]+$/, '').toLowerCase() : p.toLowerCase(); };
            var isOut = function (p) { return excluded.some(function (x) { return norm(x) === norm(p); }); };
            el('roots').innerHTML = '<span class="cl-muted cl-small">' + e('settings.loadingUsers') + '</span>';
            api('rootfolders').then(function (r) {
                var rows = [];
                var seen = [];
                var add = function (path, from) {
                    if (seen.indexOf(norm(path)) >= 0) return;
                    seen.push(norm(path));
                    rows.push('<label class="cl-check"><input type="checkbox" class="cl-root" value="' + esc(path) + '"' + (isOut(path) ? ' checked' : '') + '> ' + e('roots.leaveOut', { path: path, from: from }) + '</label>');
                };
                (r.sonarr || []).forEach(function (p) { add(p, 'Sonarr'); });
                (r.radarr || []).forEach(function (p) { add(p, 'Radarr'); });
                excluded.forEach(function (p) { add(p, t('roots.missing')); });
                el('roots').innerHTML = rows.length ? rows.join('') : '<span class="cl-muted cl-small">' + e('roots.none') + '</span>';
            }).catch(function (err) { el('roots').innerHTML = '<span class="cl-error">' + esc(err.message) + '</span>'; });
        }

        // Ignored users: a list with a remove button each, and a drop-down to add one (works for any number of users).
        function loadUsers(excluded) {
            state.excluded = excluded.slice();
            el('users').innerHTML = '<span class="cl-muted cl-small">' + e('settings.loadingUsers') + '</span>';
            api('users').then(function (users) {
                state.users = users.slice().sort(function (a, b) { return a.name.localeCompare(b.name); });
                renderUsers();
            }).catch(function (err) {
                state.users = [];
                renderUsers();
                el('users').insertAdjacentHTML('beforeend', '<span class="cl-error">' + esc(err.message) + '</span>');
            });
        }

        function renderUsers() {
            var nameOf = function (id) { var u = state.users.filter(function (x) { return x.id === id; })[0]; return u ? u.name : t('settings.unknownUser', { id: id }); };
            var others = state.users.filter(function (u) { return state.excluded.indexOf(u.id) < 0; });
            el('users').innerHTML =
                (state.excluded.length
                    ? '<ul class="cl-ignored">' + state.excluded.map(function (id) {
                        return '<li><span>' + esc(nameOf(id)) + '</span> <button type="button" class="cl-btn cl-small cl-unignore" data-id="' + esc(id) + '" title="' + e('settings.unignoreTitle', { name: nameOf(id) }) + '">' + e('settings.unignore') + '</button></li>';
                    }).join('') + '</ul>'
                    : '<p class="cl-muted cl-small">' + e('settings.noneIgnored') + '</p>') +
                (state.users.length
                    ? '<label>' + e('settings.addIgnored') + '<select data-el="addIgnored"><option value="">' + e('settings.pickUser') + '</option>' +
                        others.map(function (u) { return '<option value="' + esc(u.id) + '">' + esc(u.name) + '</option>'; }).join('') + '</select></label>'
                    : '<span class="cl-muted cl-small">' + e('settings.noUsers') + '</span>');
            all('.cl-unignore').forEach(function (b) {
                b.addEventListener('click', function () {
                    var id = b.getAttribute('data-id');
                    state.excluded = state.excluded.filter(function (x) { return x !== id; });
                    renderUsers();
                });
            });
            var pick = el('addIgnored');
            if (pick) {
                pick.addEventListener('change', function () {
                    if (pick.value && state.excluded.indexOf(pick.value) < 0) state.excluded.push(pick.value);
                    renderUsers();
                    var again = el('addIgnored');
                    if (again) again.focus();
                });
            }
        }

        function renderHttps() {
            var h = state.status.https || {};
            el('httpsState').innerHTML = h.active
                ? '<span class="cl-ok">' + e('https.on', { port: h.port, certificate: h.certificate }) + '</span>'
                : h.error ? '<span class="cl-error">' + esc(h.error) + '</span>' : e('https.off');
            el('restartRow').classList.toggle('cl-hidden', !h.restartNeeded);
        }

        return { show: show, refreshStatus: loadStatus, ready: ready };
    }

    window.ClearrUI = { mount: mount, fmtDate: fmtDate, t: t, msg: msg, translate: translate, loadLanguage: loadLanguage, languages: LANGUAGES };
})();
