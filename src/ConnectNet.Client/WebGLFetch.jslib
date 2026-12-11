// The browser's fetch for WebGLFetchHandler, in a Unity WebGL player. A request is created,
// given its headers and sent. Its response body is handed over a part at a time, and only
// when the player asks for the next part, so the browser holds back what is not read yet.
var ConnectNetFetchLibrary = {
    $ConnectNetFetch: {
        // The requests under way, by the number the player gave them. A request leaves when
        // it ends or is aborted, and the player hears nothing of it after that.
        calls: {},

        // Hands a string to `use` as UTF-8 that is freed when `use` returns.
        withString: function (text, use) {
            var size = lengthBytesUTF8(text) + 1;
            var pointer = _malloc(size);
            stringToUTF8(text, pointer, size);
            try {
                use(pointer);
            } finally {
                _free(pointer);
            }
        },
    },

    // Takes the functions of the player that hear of a response: each of its headers, then
    // its status, then each part of its body that was asked for, and how the request ended
    // (0: the body is complete, 1: it failed, 2: it reached its timeout).
    ConnectNetFetch_Init: function (onHeader, onResponse, onPart, onEnd) {
        ConnectNetFetch.header = function (id, name, value) {
            ConnectNetFetch.withString(name, function (namePointer) {
                ConnectNetFetch.withString(value, function (valuePointer) {
                    {{{ makeDynCall('viii', 'onHeader') }}}(id, namePointer, valuePointer);
                });
            });
        };
        ConnectNetFetch.response = function (id, status) {
            {{{ makeDynCall('vii', 'onResponse') }}}(id, status);
        };
        ConnectNetFetch.part = function (id, pointer, length) {
            {{{ makeDynCall('viii', 'onPart') }}}(id, pointer, length);
        };
        ConnectNetFetch.end = function (id, how, message) {
            ConnectNetFetch.withString(message, function (pointer) {
                {{{ makeDynCall('viii', 'onEnd') }}}(id, how, pointer);
            });
        };
    },

    ConnectNetFetch_Create: function (id) {
        var call = {
            headers: new Headers(),
            controller: new AbortController(),
            timer: 0,
            // Of the response body, once there is a response with one.
            reader: null,
            // What the reader gave beyond the part that was asked for.
            rest: null,
        };
        // Ends the request for the player, unless it has ended.
        call.end = function (how, error) {
            if (ConnectNetFetch.calls[id] !== call) {
                return;
            }
            delete ConnectNetFetch.calls[id];
            clearTimeout(call.timer);
            ConnectNetFetch.end(id, how, error ? String(error) : '');
        };
        call.fail = function (error) {
            call.end(1, error);
        };
        ConnectNetFetch.calls[id] = call;
    },

    // Returns 1 when the header was taken and 0 when the browser refuses its name or value.
    ConnectNetFetch_Header: function (id, name, value) {
        try {
            ConnectNetFetch.calls[id].headers.append(UTF8ToString(name), UTF8ToString(value));
            return 1;
        } catch (refused) {
            return 0;
        }
    },

    // A bodyLength below zero is a request without a body. A timeout of zero is none.
    ConnectNetFetch_Send: function (id, method, url, body, bodyLength, timeoutMilliseconds) {
        var call = ConnectNetFetch.calls[id];
        if (timeoutMilliseconds > 0) {
            call.timer = setTimeout(function () {
                call.controller.abort();
                call.end(2);
            }, timeoutMilliseconds);
        }
        fetch(UTF8ToString(url), {
            method: UTF8ToString(method),
            headers: call.headers,
            body: bodyLength < 0 ? undefined : HEAPU8.slice(body, body + bodyLength),
            signal: call.controller.signal,
            // A redirect is not followed: the request, with what it carries, goes only
            // where the player sent it.
            redirect: 'error',
            // Cookies and the like go with a request to the page's own origin, and with no
            // other.
            credentials: 'same-origin',
        }).then(function (response) {
            if (ConnectNetFetch.calls[id] !== call) {
                return;
            }
            call.reader = response.body ? response.body.getReader() : null;
            response.headers.forEach(function (value, name) {
                ConnectNetFetch.header(id, name, value);
            });
            ConnectNetFetch.response(id, response.status);
        }, call.fail);
    },

    // Asks for the next part of the response body, of at most `most` bytes. The answer comes
    // later: the part, or the end of the request.
    ConnectNetFetch_Read: function (id, most) {
        var call = ConnectNetFetch.calls[id];
        if (!call) {
            return;
        }
        var next = call.rest
            ? Promise.resolve({ done: false, value: call.rest })
            : call.reader ? call.reader.read() : Promise.resolve({ done: true });
        call.rest = null;
        next.then(function (result) {
            if (ConnectNetFetch.calls[id] !== call) {
                return;
            }
            if (result.done) {
                call.end(0);
                return;
            }
            var bytes = result.value;
            if (bytes.length > most) {
                call.rest = bytes.subarray(most);
                bytes = bytes.subarray(0, most);
            }
            if (bytes.length === 0) {
                ConnectNetFetch.part(id, 0, 0);
                return;
            }
            var pointer = _malloc(bytes.length);
            if (!pointer) {
                call.controller.abort();
                call.end(1, 'out of memory');
                return;
            }
            HEAPU8.set(bytes, pointer);
            try {
                ConnectNetFetch.part(id, pointer, bytes.length);
            } finally {
                _free(pointer);
            }
        }, call.fail);
    },

    ConnectNetFetch_Abort: function (id) {
        var call = ConnectNetFetch.calls[id];
        if (!call) {
            return;
        }
        delete ConnectNetFetch.calls[id];
        clearTimeout(call.timer);
        call.controller.abort();
    },
};

autoAddDeps(ConnectNetFetchLibrary, '$ConnectNetFetch');
mergeInto(LibraryManager.library, ConnectNetFetchLibrary);
