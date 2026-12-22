// '$UTF8ToString' only exists as a library symbol on newer Emscripten; on older
// versions (Unity 2022.3) UTF8ToString is always available and must not be listed.
var PurrRtcUtf8Deps = LibraryManager.library['$UTF8ToString'] ? ['$UTF8ToString'] : [];

// Data-channel delivery values match LiteNetLib's DeliveryMethod enum.
var PurrRtcLibrary = {
    $PurrRtc__deps: ['malloc', 'free'],
    $PurrRtc: {
        nextId: 1,
        sessions: {},
        setupTimeout: 4000,
        unreliableBufferLimit: 64 * 1024,
        reliableBufferLimit: 1024 * 1024,
        recvPtr: 0,
        recvCap: 0,
        recvBusy: false,
        sendBuf: null,
        closesWithPage: false,

        acquireRecv: function (length) {
            if (length <= 0) return 0;
            if (!PurrRtc.recvBusy) {
                if (length > PurrRtc.recvCap) {
                    var nextCap = PurrRtc.recvCap || 4096;
                    while (nextCap < length) nextCap *= 2;
                    var nextPtr = _malloc(nextCap);
                    if (!nextPtr) return 0;
                    if (PurrRtc.recvPtr) _free(PurrRtc.recvPtr);
                    PurrRtc.recvPtr = nextPtr;
                    PurrRtc.recvCap = nextCap;
                }
                PurrRtc.recvBusy = true;
                return PurrRtc.recvPtr;
            }
            return _malloc(length);
        },

        releaseRecv: function (pointer) {
            if (!pointer) return;
            if (pointer === PurrRtc.recvPtr && PurrRtc.recvBusy) {
                PurrRtc.recvBusy = false;
            } else {
                _free(pointer);
            }
        },

        // A closed tab does not close its peer connections in a way the other side notices: the relay kept a host that
        // left for about 30 seconds. The page is going away, so the game itself is not called.
        // Direct links are left alone. A player who loses one leaves the relay's room too, and if the relay hears that
        // before the host's own goodbye, it deletes the room and nobody can take over the match.
        closeWithPage: function () {
            if (PurrRtc.closesWithPage || typeof window === 'undefined') return;
            PurrRtc.closesWithPage = true;
            window.addEventListener('pagehide', function (event) {
                // Kept for the back button: the page may come back with its connections.
                if (event.persisted) return;
                Object.keys(PurrRtc.sessions).forEach(function (id) {
                    if (!PurrRtc.sessions[id].peer) PurrRtc.dispose(PurrRtc.sessions[id]);
                });
            });
        },

        live: function (session) {
            return session.active && PurrRtc.sessions[session.id] === session;
        },

        dispose: function (session) {
            if (!PurrRtc.live(session)) return false;
            session.active = false;
            delete PurrRtc.sessions[session.id];
            clearTimeout(session.timer);
            if (session.abort) session.abort.abort();
            Object.keys(session.channels).forEach(function (key) {
                var channel = session.channels[key];
                channel.onopen = channel.onclose = channel.onerror = channel.onmessage = null;
                try { channel.close(); } catch (_) { }
            });
            if (session.pc) {
                session.pc.ondatachannel = null;
                session.pc.onicecandidate = null;
                session.pc.onconnectionstatechange = null;
                session.pc.oniceconnectionstatechange = null;
                session.pc.onicegatheringstatechange = null;
                try { session.pc.close(); } catch (_) { }
            }
            return true;
        },

        fail: function (session, message) {
            if (!PurrRtc.live(session)) return;
            var connected = session.connected;
            PurrRtc.dispose(session);
            if (session.peer) {
                session.error(message || 'WebRTC peer connection closed.');
                session.closed();
                return;
            }
            // Switching protocols after connecting would replay room authentication.
            if (connected) {
                session.error(message || 'WebRTC connection closed.');
                session.closed();
            } else {
                session.fallback();
            }
        },

        receive: function (session, method, event) {
            if (!PurrRtc.live(session) || !session.connected) return;
            if (!(event.data instanceof ArrayBuffer)) {
                PurrRtc.fail(session, 'WebRTC received a non-binary message.');
                return;
            }
            var bytes = new Uint8Array(event.data);
            if (bytes.length > 65535 || bytes.length > session.maxMessageSize + (method === 1 ? 4 : 0)) {
                PurrRtc.fail(session, 'WebRTC message exceeds the transport size limit.');
                return;
            }
            // Relay authentication is the first reliable-ordered response. Other
            // SCTP streams can overtake it, so preserve its position in Unity's queue.
            if (!session.receivedOrdered && method !== 2) {
                if (method === 0) {
                    if (session.earlyReliableBytes + bytes.length > PurrRtc.reliableBufferLimit ||
                        session.earlyReliable.length >= 256) {
                        PurrRtc.fail(session, 'WebRTC received too much data before authentication.');
                        return;
                    }
                    session.earlyReliable.push(bytes);
                    session.earlyReliableBytes += bytes.length;
                }
                return;
            }
            if (method === 1) {
                if (bytes.length < 4) {
                    PurrRtc.fail(session, 'WebRTC received an invalid sequenced message.');
                    return;
                }
                var sequence = (bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24)) >>> 0;
                if (session.receiveSequence !== null) {
                    var distance = (sequence - session.receiveSequence) >>> 0;
                    if (distance === 0 || distance >= 0x80000000) return;
                }
                session.receiveSequence = sequence;
                bytes = bytes.subarray(4);
            }
            session.data(bytes, method);
            if (method === 2 && !session.receivedOrdered) {
                session.receivedOrdered = true;
                var pending = session.earlyReliable;
                session.earlyReliable = [];
                session.earlyReliableBytes = 0;
                pending.forEach(function (packet) {
                    if (PurrRtc.live(session)) session.data(packet, 0);
                });
            }
        },

        createChannel: function (session, method, options) {
            var channel = session.pc.createDataChannel('purr-' + method, options);
            PurrRtc.bindChannel(session, method, channel);
        },

        bindChannel: function (session, method, channel) {
            session.channels[method] = channel;
            channel.binaryType = 'arraybuffer';
            channel.onopen = function () {
                if (!PurrRtc.live(session) || session.connected) return;
                var methods = [0, 1, 2, 4];
                if (!methods.every(function (key) {
                    return session.channels[key] && session.channels[key].readyState === 'open';
                })) return;
                session.connected = true;
                clearTimeout(session.timer);
                session.opened();
            };
            channel.onmessage = function (event) { PurrRtc.receive(session, method, event); };
            channel.onclose = function () { PurrRtc.fail(session, 'WebRTC data channel closed.'); };
            channel.onerror = function () { PurrRtc.fail(session, 'WebRTC data channel error.'); };
        },

        negotiate: async function (session, endpoint) {
            if (!PurrRtc.live(session)) return;
            try {
                if (typeof RTCPeerConnection !== 'function' || typeof fetch !== 'function' ||
                    (typeof isSecureContext !== 'undefined' && !isSecureContext)) {
                    PurrRtc.fail(session);
                    return;
                }
                var pc = session.pc = new RTCPeerConnection({ iceServers: [], bundlePolicy: 'max-bundle' });
                var checkConnection = function () {
                    if (pc.connectionState === 'failed' || pc.connectionState === 'closed' ||
                        pc.iceConnectionState === 'failed' || pc.iceConnectionState === 'closed')
                        PurrRtc.fail(session, 'WebRTC connection failed.');
                };
                pc.onconnectionstatechange = checkConnection;
                pc.oniceconnectionstatechange = checkConnection;
                PurrRtc.createChannel(session, 0, { ordered: false });
                PurrRtc.createChannel(session, 1, { ordered: false, maxRetransmits: 0 });
                PurrRtc.createChannel(session, 2, { ordered: true });
                PurrRtc.createChannel(session, 4, { ordered: false, maxRetransmits: 0 });

                var offer = await pc.createOffer();
                if (!PurrRtc.live(session)) return;
                await pc.setLocalDescription(offer);
                if (!PurrRtc.live(session)) return;
                if (pc.iceGatheringState !== 'complete') {
                    await new Promise(function (resolve) {
                        pc.onicegatheringstatechange = function () {
                            if (pc.iceGatheringState === 'complete') {
                                pc.onicegatheringstatechange = null;
                                resolve();
                            }
                        };
                        // Gathering can finish between the check and handler installation.
                        pc.onicegatheringstatechange();
                    });
                }
                if (!PurrRtc.live(session)) return;
                session.abort = typeof AbortController === 'function' ? new AbortController() : null;
                var response = await fetch(endpoint, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ type: 'offer', sdp: pc.localDescription.sdp }),
                    signal: session.abort ? session.abort.signal : undefined,
                    credentials: 'omit',
                    cache: 'no-store'
                });
                if (!PurrRtc.live(session)) return;
                if (!response.ok) throw new Error('WebRTC negotiation failed (' + response.status + ').');
                var answer = await response.json();
                if (!PurrRtc.live(session)) return;
                if (!answer || answer.type !== 'answer' || typeof answer.sdp !== 'string')
                    throw new Error('Invalid WebRTC negotiation response.');
                await pc.setRemoteDescription({ type: 'answer', sdp: answer.sdp });
            } catch (error) {
                PurrRtc.fail(session, error && error.message ? error.message : 'WebRTC negotiation failed.');
            }
        },

        connect: function (endpoint, maxMessageSize, opened, closed, data, error, fallback) {
            var session = {
                id: PurrRtc.nextId++, active: true, connected: false,
                pc: null, abort: null, channels: {},
                maxMessageSize: Math.min(maxMessageSize, 65535),
                sendSequence: 0, receiveSequence: null,
                receivedOrdered: false, earlyReliable: [], earlyReliableBytes: 0,
                opened: opened, closed: closed, data: data, error: error, fallback: fallback
            };
            PurrRtc.sessions[session.id] = session;
            PurrRtc.closeWithPage();
            session.timer = setTimeout(function () { PurrRtc.fail(session, 'WebRTC connection timed out.'); }, PurrRtc.setupTimeout);
            // The managed instance must be registered before any callback can run.
            Promise.resolve().then(function () { PurrRtc.negotiate(session, endpoint); });
            return session.id;
        },

        send: function (id, bytes, method) {
            var session = PurrRtc.sessions[id];
            if (!session || !session.connected) return;
            if (method === 3) method = 2;
            var channel = session.channels[method];
            var unreliable = method === 1 || method === 4;
            if (!channel || channel.readyState !== 'open') {
                PurrRtc.fail(session, 'WebRTC delivery channel is unavailable.');
                return;
            }
            var wireLength = bytes.length + (method === 1 ? 4 : 0);
            var remoteLimit = session.pc.sctp && session.pc.sctp.maxMessageSize;
            if (bytes.length > session.maxMessageSize || wireLength > 65535 || (remoteLimit > 0 && wireLength > remoteLimit)) {
                PurrRtc.fail(session, 'WebRTC message exceeds the transport size limit.');
                return;
            }
            if (unreliable && channel.bufferedAmount + wireLength > PurrRtc.unreliableBufferLimit) return;
            if (!unreliable && channel.bufferedAmount + wireLength > PurrRtc.reliableBufferLimit) {
                PurrRtc.fail(session, 'WebRTC reliable send buffer is full.');
                return;
            }
            // Copy out of WebAssembly memory into a reusable non-shared scratch buffer;
            // RTCDataChannel.send copies the view synchronously before returning.
            if (!PurrRtc.sendBuf || PurrRtc.sendBuf.length < wireLength) {
                var cap = PurrRtc.sendBuf ? PurrRtc.sendBuf.length : 4096;
                while (cap < wireLength) cap = Math.min(65535, cap * 2);
                PurrRtc.sendBuf = new Uint8Array(cap);
            }
            var sendBuf = PurrRtc.sendBuf;
            if (method === 1) {
                var seq = session.sendSequence;
                session.sendSequence = (seq + 1) >>> 0;
                sendBuf[0] = seq & 0xff;
                sendBuf[1] = (seq >>> 8) & 0xff;
                sendBuf[2] = (seq >>> 16) & 0xff;
                sendBuf[3] = (seq >>> 24) & 0xff;
                if (bytes.length > 0) sendBuf.set(bytes, 4);
            } else if (bytes.length > 0) {
                sendBuf.set(bytes, 0);
            }
            try {
                channel.send(sendBuf.subarray(0, wireLength));
            } catch (error) {
                // Unreliable updates have no application-side retry queue.
                if (!unreliable || !error || error.name !== 'OperationError')
                    PurrRtc.fail(session, error && error.message ? error.message : 'WebRTC send failed.');
            }
        }
    },

    PurrRtc_Connect__deps: ['$stringToNewUTF8', 'malloc', 'free'].concat(PurrRtcUtf8Deps),
    PurrRtc_Connect: function (endpointPtr, maxMessageSize, opened, closed, data, error, fallback) {
        var id = PurrRtc.connect(UTF8ToString(endpointPtr), maxMessageSize,
            function () { {{{ makeDynCall('vi', 'opened') }}}(id); },
            function () { {{{ makeDynCall('vi', 'closed') }}}(id); },
            function (bytes, method) {
                var length = bytes.length;
                var pointer = PurrRtc.acquireRecv(length);
                if (length > 0 && !pointer) return;
                try {
                    if (length > 0) HEAPU8.set(bytes, pointer);
                    {{{ makeDynCall('viiii', 'data') }}}(id, pointer, length, method);
                } finally { PurrRtc.releaseRecv(pointer); }
            },
            function (message) {
                var pointer = stringToNewUTF8(message);
                try { {{{ makeDynCall('vii', 'error') }}}(id, pointer); }
                finally { _free(pointer); }
            },
            function () { {{{ makeDynCall('vi', 'fallback') }}}(id); });
        return id;
    },

    PurrRtc_Disconnect: function (id) {
        var session = PurrRtc.sessions[id];
        if (session && PurrRtc.dispose(session)) session.closed();
    },

    PurrRtc_Send: function (id, pointer, offset, length, method) {
        PurrRtc.send(id, HEAPU8.subarray(pointer + offset, pointer + offset + length), method);
    }
};

autoAddDeps(PurrRtcLibrary, '$PurrRtc');
mergeInto(LibraryManager.library, PurrRtcLibrary);
