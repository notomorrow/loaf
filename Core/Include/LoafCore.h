#pragma once

// The C API Loaf calls. Requests and events are UTF-8 JSON objects, so the API stays five functions however many
// operations the library gains.
//
// A request is {"id": 7, "session": "ws:C:/Work/Game", "op": "ws.status", "args": {...}}. The session names who runs
// it: "app" for the machine's own state, "server:host:port" for a server, "ws:<root>" for a workspace. Each session has
// one worker thread, so its requests run one at a time in the order they were sent. "ws+<lane>:<root>" is another session
// over the same workspace, for reading what shouldn't wait for the first one's scans and syncs; a lane is any word.
//
// An event is one of:
//     {"id": 7, "op": "ws.status", "ok": true, "data": {...}, "lines": [...], "user": "...", "connected": true}
//     {"id": 7, "op": "ws.status", "ok": false, "error": "...", "code": "OutOfDate", "paths": [...], "lines": [...]}
//     {"id": 7, "op": "ws.sync", "progress": {...}}
// where lines are the `<state> <path> <detail>` lines the crumb command prints for the same operation.

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
	#if defined(LOAF_CORE_BUILD)
		#define LOAF_API __declspec(dllexport)
	#else
		#define LOAF_API __declspec(dllimport)
	#endif
#else
	#define LOAF_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

/// Called on a worker thread whenever an event is queued, so the front end knows to call LoafPoll.
typedef void (*LoafWakeFunction)(void* user);

/// Starts the library on the calling thread. Returns 0, or 1 when it was started before.
LOAF_API int32_t LoafStart(LoafWakeFunction wake, void* user);

/// Lets every session's running request finish, drops the queued ones and joins the worker threads.
LOAF_API void LoafStop(void);

/// Queues a request. Returns 0, or 1 when the library isn't started. A request that can't be read is answered with a
/// failed event.
LOAF_API int32_t LoafSend(const char* request, size_t length);

/// Asks a running request to stop at its next safe point, as sync and submit allow between files and stages. One still
/// waiting its turn isn't started.
LOAF_API void LoafCancel(uint64_t id);

/// Takes the oldest queued event as NUL-terminated UTF-8 JSON, to be released with LoafFree, or returns null.
LOAF_API char* LoafPoll(void);

/// Releases an event LoafPoll returned.
LOAF_API void LoafFree(char* event);

#ifdef __cplusplus
}
#endif
