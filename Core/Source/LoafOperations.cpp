#include "LoafOperations.hpp"

#include "LoafJson.hpp"
#include "LoafRuntime.hpp"

#include <Core/Reflection/Enum.hpp>
#include <Crumb/Client/PendingChanges.hpp>

namespace CR::Loaf {

namespace {

JSONValue LinesToJson(Span<const Cli::OutputLine> lines)
{
	JSONArray array;
	array.Reserve(lines.Size());

	for (const Cli::OutputLine& line : lines)
	{
		JSONObject object;
		object.Set("state", JSONValue(line.State.View()));
		object.Set("path", JSONValue(line.Path.View()));
		object.Set("detail", JSONValue(line.Detail.View()));
		array.PushBack(JSONValue(std::move(object)));
	}

	return JSONValue(std::move(array));
}

void FindIn(Span<const OperationEntry> entries, StringView name, const OperationEntry*& out_entry)
{
	for (const OperationEntry& entry : entries)
	{
		if (entry.Name == name)
		{
			out_entry = &entry;
		}
	}
}

} // namespace

void OperationContext::Progress(JSONObject progress) const
{
	JSONObject event;
	event.Set("id", JSONValue(Id));
	event.Set("op", JSONValue(Op));
	event.Set("progress", JSONValue(std::move(progress)));
	pRuntime->PushEvent(JSONValue(std::move(event)));
}

bool OperationContext::IsCancelled() const
{
	return pRuntime->IsCancelled(Id) || (bOnlyReads && pRuntime->IsStopping());
}

void OperationContext::AddLines(Array<Cli::OutputLine>&& lines)
{
	for (Cli::OutputLine& line : lines)
	{
		Lines.PushBack(std::move(line));
	}
}

const OperationEntry* FindOperation(StringView name)
{
	const OperationEntry* entry = nullptr;
	FindIn(GetAppOperations(), name, entry);
	FindIn(GetServerOperations(), name, entry);
	FindIn(GetWorkspaceOperations(), name, entry);
	FindIn(GetHistoryOperations(), name, entry);
	FindIn(GetShelfOperations(), name, entry);
	FindIn(GetPancakeOperations(), name, entry);

	return entry;
}

void RunOperation(Runtime& runtime, Session& session, const OperationEntry& entry, uint64 id, const JSONValue& args)
{
	OperationContext context;
	context.pRuntime = &runtime;
	context.pSession = &session;
	context.Id = id;
	context.Op = entry.Name;
	context.pArgs = &args;
	context.bOnlyReads = entry.bOnlyReads;

	// What was cancelled while it waited its turn isn't started, so clicking through files leaves no queue behind. Nor is
	// a queued look at something when Loaf closes: only what changes files or the server is finished then.
	if (context.IsCancelled())
	{
		runtime.ForgetCancel(id);
		runtime.PushEvent(MakeFailedEvent(id, entry.Name, String(MakeCancelledError().Message()), EErrorCode::None, {}));

		return;
	}

	ClientResult<> prepared = session.Prepare();
	ClientResult<JSONValue> result =
		prepared ? entry.Function(context) : ClientResult<JSONValue>(std::unexpected(std::move(prepared.error())));

	runtime.ForgetCancel(id);

	if (!result)
	{
		const RemoteError& error = result.error();
		JSONValue event = MakeFailedEvent(
			id,
			entry.Name,
			String(error.Message()),
			error.Code(),
			Span<const String>(error.Paths().Data(), error.Paths().Size()));
		event.AsObject().Set("lines", LinesToJson(Span<const Cli::OutputLine>(context.Lines.Data(), context.Lines.Size())));
		event.AsObject().Set("session", JSONValue(session.GetKey()));
		event.AsObject().Set("user", JSONValue(session.GetUserName()));
		event.AsObject().Set("connected", JSONValue(session.IsConnected()));
		runtime.PushEvent(event);

		return;
	}

	JSONObject event;
	event.Set("id", JSONValue(id));
	event.Set("op", JSONValue(entry.Name));
	event.Set("ok", JSONValue(true));
	event.Set("data", std::move(*result));
	event.Set("lines", LinesToJson(Span<const Cli::OutputLine>(context.Lines.Data(), context.Lines.Size())));
	event.Set("session", JSONValue(session.GetKey()));
	event.Set("user", JSONValue(session.GetUserName()));
	event.Set("connected", JSONValue(session.IsConnected()));
	runtime.PushEvent(JSONValue(std::move(event)));
}

JSONValue MakeFailedEvent(uint64 id, StringView op, String message, EErrorCode code, Span<const String> paths)
{
	JSONObject event;
	event.Set("id", JSONValue(id));
	event.Set("op", JSONValue(op));
	event.Set("ok", JSONValue(false));
	event.Set("error", JSONValue(std::move(message)));
	event.Set("code", JSONValue(GetEnum<EErrorCode>().NameOf(code)));
	event.Set("paths", StringsToJson(paths));

	return JSONValue(std::move(event));
}

RemoteError MakeCancelledError()
{
	return RemoteError(Error(String("Cancelled; running it again finishes the job")));
}

Workspace& GetWorkspace(OperationContext& context)
{
	return context.pSession->GetWorkspace();
}

TransferOptions MakeTransfer(OperationContext& context)
{
	TransferOptions options;
	options.MaxConnections = GetWorkspace(context).GetConfig().TransferConnections;
	options.pTasks = &context.pRuntime->GetTasks();

	return options;
}

ClientResult<PendingChangeId> ReadPendingChange(OperationContext& context, StringView name)
{
	const String text = context.Arg(name).ToString();

	if (text.IsEmpty())
	{
		return kDefaultPendingChange;
	}

	CR_TRY_ASSIGN(const PendingChangeId change, ParsePendingChangeId(text.View()));

	return change;
}

} // namespace CR::Loaf
