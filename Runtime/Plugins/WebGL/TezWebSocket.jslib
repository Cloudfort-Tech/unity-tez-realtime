// Browser WebSockets for the Tez SDK (see Browser/TezBrowserSocket.cs).
//
// Everything is polled from C#: nothing here calls back into the player.
// Strings cross the border as UTF-8 bytes, so the file needs no Emscripten
// string helpers, whose names differ between Unity versions.
mergeInto(LibraryManager.library, {
  $TezWs: {
    next: 1,
    sockets: {},
    bytes: function (ptr, length) {
      return HEAPU8.slice(ptr, ptr + length); // a copy: the heap may move
    },
    text: function (ptr, length) {
      return new TextDecoder().decode(TezWs.bytes(ptr, length));
    }
  },

  TezWsOpen__deps: ['$TezWs'],
  TezWsOpen: function (urlPtr, urlLength) {
    var id = TezWs.next++;
    var socket = { ws: null, state: 0, error: '', frames: [] };
    TezWs.sockets[id] = socket;
    try {
      var ws = new WebSocket(TezWs.text(urlPtr, urlLength));
      ws.binaryType = 'arraybuffer';
      ws.onopen = function () {
        socket.state = 1;
      };
      ws.onmessage = function (event) {
        var isText = typeof event.data === 'string';
        socket.frames.push({
          text: isText,
          data: isText ? new TextEncoder().encode(event.data) : new Uint8Array(event.data)
        });
      };
      ws.onclose = function (event) {
        var what = socket.state === 1 ? 'connection closed' : 'could not connect';
        socket.error = what + ' (code ' + event.code + (event.reason ? ', ' + event.reason : '') + ')';
        socket.state = 2;
      };
      socket.ws = ws;
    } catch (e) {
      // Bad URL, or ws:// from an https:// page.
      socket.error = String((e && e.message) || e);
      socket.state = 2;
    }
    return id;
  },

  // 0 connecting, 1 open, 2 closed.
  TezWsState__deps: ['$TezWs'],
  TezWsState: function (id) {
    var socket = TezWs.sockets[id];
    return socket ? socket.state : 2;
  },

  // Writes the error as UTF-8, returns its length in bytes.
  TezWsError__deps: ['$TezWs'],
  TezWsError: function (id, ptr, capacity) {
    var socket = TezWs.sockets[id];
    if (!socket) return 0;
    var bytes = new TextEncoder().encode(socket.error).subarray(0, capacity);
    HEAPU8.set(bytes, ptr);
    return bytes.length;
  },

  // Returns 0 when the socket is not open.
  TezWsSend__deps: ['$TezWs'],
  TezWsSend: function (id, ptr, length, isText) {
    var socket = TezWs.sockets[id];
    if (!socket || socket.state !== 1 || socket.ws.readyState !== 1) return 0;
    socket.ws.send(isText ? TezWs.text(ptr, length) : TezWs.bytes(ptr, length));
    return 1;
  },

  // Kind of the oldest received frame: 0 none, 1 binary, 2 text.
  TezWsNextKind__deps: ['$TezWs'],
  TezWsNextKind: function (id) {
    var socket = TezWs.sockets[id];
    if (!socket || socket.frames.length === 0) return 0;
    return socket.frames[0].text ? 2 : 1;
  },

  TezWsNextLength__deps: ['$TezWs'],
  TezWsNextLength: function (id) {
    var socket = TezWs.sockets[id];
    return socket && socket.frames.length > 0 ? socket.frames[0].data.length : 0;
  },

  // Removes the oldest frame, returns the number of bytes written.
  TezWsRead__deps: ['$TezWs'],
  TezWsRead: function (id, ptr, capacity) {
    var socket = TezWs.sockets[id];
    if (!socket || socket.frames.length === 0) return 0;
    var data = socket.frames.shift().data;
    if (data.length > capacity) data = data.subarray(0, capacity);
    HEAPU8.set(data, ptr);
    return data.length;
  },

  // Closes and forgets the socket; its id is invalid afterwards.
  TezWsClose__deps: ['$TezWs'],
  TezWsClose: function (id) {
    var socket = TezWs.sockets[id];
    if (!socket) return;
    delete TezWs.sockets[id];
    if (!socket.ws) return;
    socket.ws.onopen = socket.ws.onmessage = socket.ws.onclose = null;
    try {
      socket.ws.close(1000);
    } catch (e) {
      // Already closing.
    }
  }
});
