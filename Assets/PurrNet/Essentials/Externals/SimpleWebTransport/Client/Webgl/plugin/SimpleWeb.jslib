// this will create a global object
const SimpleWeb = {
    webSockets: [],
    next: 1,
    recvPtr: 0,
    recvCap: 0,
    recvBusy: false,
    sendBuf: null,
    emptyBuf: null,
    GetWebSocket: function (index) {
        return SimpleWeb.webSockets[index]
    },
    AddNextSocket: function (webSocket) {
        var index = SimpleWeb.next;
        SimpleWeb.next++;
        SimpleWeb.webSockets[index] = webSocket;
        return index;
    },
    RemoveSocket: function (index) {
        SimpleWeb.webSockets[index] = undefined;
    },
    AcquireRecv: function (length) {
        var needed = length > 0 ? length : 1;
        if (!SimpleWeb.recvBusy) {
            if (needed > SimpleWeb.recvCap) {
                var nextCap = SimpleWeb.recvCap || 4096;
                while (nextCap < needed) nextCap *= 2;
                var nextPtr = _malloc(nextCap);
                if (!nextPtr) return 0;
                if (SimpleWeb.recvPtr) _free(SimpleWeb.recvPtr);
                SimpleWeb.recvPtr = nextPtr;
                SimpleWeb.recvCap = nextCap;
            }
            SimpleWeb.recvBusy = true;
            return SimpleWeb.recvPtr;
        }
        return _malloc(needed);
    },
    ReleaseRecv: function (pointer) {
        if (!pointer) return;
        if (pointer === SimpleWeb.recvPtr && SimpleWeb.recvBusy) {
            SimpleWeb.recvBusy = false;
        } else {
            _free(pointer);
        }
    }
};

function IsConnected(index) {
    var webSocket = SimpleWeb.GetWebSocket(index);
    if (webSocket) {
        return webSocket.readyState === webSocket.OPEN;
    }
    else {
        return false;
    }
}

function Connect(addressPtr, openCallbackPtr, closeCallBackPtr, messageCallbackPtr, errorCallbackPtr) {
    const address = UTF8ToString(addressPtr);
    console.log("Connecting to " + address);
    // Create webSocket connection.
    var webSocket = new WebSocket(address);
    webSocket.binaryType = 'arraybuffer';
    const index = SimpleWeb.AddNextSocket(webSocket);

    // Connection opened
    webSocket.addEventListener('open', function (event) {
        console.log("Connected to " + address);
        {{{ makeDynCall('vi', 'openCallbackPtr') }}}(index);
    });
    webSocket.addEventListener('close', function (event) {
        console.log("Disconnected from " + address);
        {{{ makeDynCall('vi', 'closeCallBackPtr') }}}(index);
    });

    // Listen for messages
    webSocket.addEventListener('message', function (event) {
        if (event.data instanceof ArrayBuffer) {
            var array = new Uint8Array(event.data);
            var arrayLength = array.length;

            var bufferPtr = SimpleWeb.AcquireRecv(arrayLength);
            if (!bufferPtr) return;
            try {
                if (arrayLength > 0) HEAPU8.set(array, bufferPtr);
                {{{ makeDynCall('viii', 'messageCallbackPtr') }}}(index, bufferPtr, arrayLength);
            } finally {
                SimpleWeb.ReleaseRecv(bufferPtr);
            }
        }
        else {
            console.error("message type not supported")
        }
    });

    webSocket.addEventListener('error', function (event) {
        console.error('Socket Error', event);

        {{{ makeDynCall('vi', 'errorCallbackPtr') }}}(index);
    });

    return index;
}

function Disconnect(index) {
    var webSocket = SimpleWeb.GetWebSocket(index);
    if (webSocket) {
        webSocket.close(1000, "Disconnect Called by PurrNet");
    }

    SimpleWeb.RemoveSocket(index);
}

function Send(index, arrayPtr, offset, length) {
    var webSocket = SimpleWeb.GetWebSocket(index);
    if (webSocket) {
        if (length > 0) {
            if (!SimpleWeb.sendBuf || SimpleWeb.sendBuf.length < length) {
                var cap = SimpleWeb.sendBuf ? SimpleWeb.sendBuf.length : 4096;
                while (cap < length) cap *= 2;
                SimpleWeb.sendBuf = new Uint8Array(cap);
            }
            var start = arrayPtr + offset;
            SimpleWeb.sendBuf.set(HEAPU8.subarray(start, start + length), 0);
            webSocket.send(SimpleWeb.sendBuf.subarray(0, length));
        } else {
            if (!SimpleWeb.emptyBuf) SimpleWeb.emptyBuf = new Uint8Array(0);
            webSocket.send(SimpleWeb.emptyBuf);
        }
        return true;
    }
    return false;
}


const SimpleWebLib = {
    $SimpleWeb__deps: ['malloc', 'free'],
    $SimpleWeb: SimpleWeb,
    IsConnected,
    Connect,
    Disconnect,
    Send
};
autoAddDeps(SimpleWebLib, '$SimpleWeb');
mergeInto(LibraryManager.library, SimpleWebLib);
