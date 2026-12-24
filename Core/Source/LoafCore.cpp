#include <LoafCore.h>

#include "LoafRuntime.hpp"

#include <Core/Threads/ThreadId.hpp>

// An older Crumb has log channels and console variables to set up before anything uses them.
#if __has_include(<Core/CVars/CVar.hpp>)
#	include <Core/CVars/CVar.hpp>
#	include <Core/Logging/Logger.hpp>
#	define LOAF_CRUMB_HAS_CVARS 1
#else
#	define LOAF_CRUMB_HAS_CVARS 0
#endif

#include <atomic>
#include <cstdlib>
#include <cstring>

namespace {

/// The one runtime the C API drives, made by LoafStart and dropped by LoafStop.
CR::UniquePtr<CR::Loaf::Runtime> gpRuntime;

/// Set by the first LoafStart, since Crumb's startup runs once per process.
std::atomic<bool> gbStarted = false;

} // namespace

extern "C" {

LOAF_API int32_t LoafStart(LoafWakeFunction wake, void* user)
{
	if (gbStarted.exchange(true))
	{
		return 1;
	}

	CR::SetCurrentThreadId(CR::gTIDMain);
#if LOAF_CRUMB_HAS_CVARS
	CR::LogChannelRegistrar::GetInstance().RegisterAll();
	CR::CVarManager::GetInstance().FinishStartup();
#endif
	gpRuntime = CR::MakeUnique<CR::Loaf::Runtime>(wake, user);

	return 0;
}

LOAF_API void LoafStop(void)
{
	gpRuntime.Reset();
}

LOAF_API int32_t LoafSend(const char* request, size_t length)
{
	if (!gpRuntime || request == nullptr)
	{
		return 1;
	}

	gpRuntime->Send(CR::StringView(request, length));

	return 0;
}

LOAF_API void LoafCancel(uint64_t id)
{
	if (gpRuntime)
	{
		gpRuntime->Cancel(id);
	}
}

LOAF_API char* LoafPoll(void)
{
	if (!gpRuntime)
	{
		return nullptr;
	}

	CR::String text;

	if (!gpRuntime->PopEvent(text))
	{
		return nullptr;
	}

	char* event = static_cast<char*>(std::malloc(text.Size() + 1));
	std::memcpy(event, text.Data(), text.Size());
	event[text.Size()] = '\0';

	return event;
}

LOAF_API void LoafFree(char* event)
{
	std::free(event);
}

} // extern "C"
