#pragma once

#include "LoafSession.hpp"

#include <Core/Containers/Array.hpp>
#include <Core/Containers/Span.hpp>
#include <Core/Containers/String.hpp>
#include <Core/Containers/StringView.hpp>
#include <Core/Json/JSON.hpp>
#include <Core/Types.hpp>
#include <Crumb/Cli/CliOutput.hpp>
#include <Crumb/Client/ClientResult.hpp>
#include <Crumb/Client/Transfer.hpp>
#include <Crumb/Common/Depot/DepotIds.hpp>
#include <Crumb/Common/Protocol/ErrorCode.hpp>

namespace CR::Loaf {

class Runtime;

/// What an operation works with while it runs on its session's worker.
/// - pRuntime : the runtime, for progress events, cancelling and the task system
/// - pSession : the session it runs in, prepared
/// - Id : the request's id
/// - Op : the operation's name
/// - Args : the request's args, an object or undefined
/// - bOnlyReads : the operation changes nothing, as its entry says
/// - Lines : the lines the matching crumb command would print, filled by the operation
struct OperationContext
{
	Runtime* pRuntime = nullptr;
	Session* pSession = nullptr;
	uint64 Id = 0;
	StringView Op;
	const JSONValue* pArgs = nullptr;
	bool bOnlyReads = false;
	Array<Cli::OutputLine> Lines;

	CR_FORCEINLINE const JSONValue& Arg(StringView name) const
	{
		return (*pArgs)[name];
	}

	/// Sends a progress event for the request.
	void Progress(JSONObject progress) const;

	/// True when the front end asked the request to stop, or is closing and the request only reads.
	bool IsCancelled() const;

	/// Appends lines to Lines.
	void AddLines(Array<Cli::OutputLine>&& lines);
};

/// Runs one operation and returns the data its event carries.
using OperationFunction = ClientResult<JSONValue> (*)(OperationContext& context);

/// One operation the C API offers.
/// - Name : what a request's op names it, such as ws.status
/// - Kind : the kind of session it runs in
/// - Function : what runs it
/// - bOnlyReads : it changes nothing, here or on the server, so there is no need to finish it when Loaf closes
struct OperationEntry
{
	StringView Name;
	ESessionKind Kind = ESessionKind::App;
	OperationFunction Function = nullptr;
	bool bOnlyReads = false;
};

Span<const OperationEntry> GetAppOperations();
Span<const OperationEntry> GetServerOperations();
Span<const OperationEntry> GetWorkspaceOperations();
Span<const OperationEntry> GetHistoryOperations();
Span<const OperationEntry> GetShelfOperations();
Span<const OperationEntry> GetPancakeOperations();

/// Returns the operation named name, or nullptr.
const OperationEntry* FindOperation(StringView name);

/// Runs an operation on the calling worker and queues its event, ok with its data and lines, or failed with the error.
void RunOperation(Runtime& runtime, Session& session, const OperationEntry& entry, uint64 id, const JSONValue& args);

/// Builds a failed event.
JSONValue MakeFailedEvent(uint64 id, StringView op, String message, EErrorCode code, Span<const String> paths);

/// The error an operation stops with when the front end cancelled it.
RemoteError MakeCancelledError();

/// The workspace of a workspace session's operation.
Workspace& GetWorkspace(OperationContext& context);

/// How a workspace session's operation moves chunks, as the workspace's config says.
TransferOptions MakeTransfer(OperationContext& context);

/// Reads the args' pending change, "default" or "p31", defaulting to the default change.
ClientResult<PendingChangeId> ReadPendingChange(OperationContext& context, StringView name = "change");

CR_FORCEINLINE Span<const String> AsSpan(const Array<String>& strings)
{
	return Span<const String>(strings.Data(), strings.Size());
}

} // namespace CR::Loaf
