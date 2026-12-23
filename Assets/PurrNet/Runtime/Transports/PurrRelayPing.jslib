// '$UTF8ToString' only exists as a library symbol on newer Emscripten; on older
// versions (Unity 2022.3) UTF8ToString is always available and must not be listed.
var PurrRelayPingUtf8Deps = LibraryManager.library['$UTF8ToString'] ? ['$UTF8ToString'] : [];

var PurrRelayPingLibrary = {
    $PurrRelayPing: {
        nextId: 1,
        jobs: {},

        timedFetch: function (url) {
            var start = performance.now();
            return fetch(url, { cache: 'no-store', mode: 'cors', credentials: 'omit' }).then(function (response) {
                return response.text().then(function () {
                    if (!response.ok) throw new Error('HTTP ' + response.status);
                    return performance.now() - start;
                });
            });
        },

        measure: function (url, pings) {
            return PurrRelayPing.timedFetch(url).then(function (first) {
                if (pings < 2) return first;
                var more = [];
                for (var i = 1; i < pings; i++) more.push(PurrRelayPing.timedFetch(url));
                return Promise.all(more).then(function (times) { return Math.min.apply(null, times); });
            });
        },

        start: function (urls, pings) {
            var id = PurrRelayPing.nextId++;
            var job = { left: urls.length, answers: [] };
            PurrRelayPing.jobs[id] = job;
            urls.forEach(function (url, index) {
                function answer(ms, error) {
                    job.left--;
                    job.answers.push({ index: index, ms: ms, error: error });
                }
                PurrRelayPing.measure(url, pings).then(function (ms) {
                    answer(ms, '');
                }, function (error) {
                    answer(-1, String(error && error.message || error || 'no answer'));
                });
            });
            return id;
        }
    },

    PurrRelayPing_Start__deps: ['$PurrRelayPing'].concat(PurrRelayPingUtf8Deps),
    PurrRelayPing_Start: function (urlsJsonPtr, pings) {
        var urls;
        try { urls = JSON.parse(UTF8ToString(urlsJsonPtr)).urls || []; } catch (_) { urls = []; }
        return PurrRelayPing.start(urls, pings);
    },

    // The answers that came since it was last asked, or 0
    PurrRelayPing_Poll__deps: ['$PurrRelayPing', '$stringToNewUTF8'],
    PurrRelayPing_Poll: function (id) {
        var job = PurrRelayPing.jobs[id];
        if (!job || !job.answers.length) return 0;
        var answers = job.answers;
        job.answers = [];
        if (!job.left) delete PurrRelayPing.jobs[id];
        return stringToNewUTF8(JSON.stringify({ results: answers }));
    },

    PurrRelayPing_Free__deps: ['free'],
    PurrRelayPing_Free: function (ptr) {
        if (ptr) _free(ptr);
    }
};

autoAddDeps(PurrRelayPingLibrary, '$PurrRelayPing');
mergeInto(LibraryManager.library, PurrRelayPingLibrary);
