#pragma once

#include <Core/Containers/Array.hpp>
#include <Core/Containers/Span.hpp>
#include <Core/Containers/String.hpp>
#include <Core/Json/JSON.hpp>
#include <Crumb/Client/History.hpp>
#include <Crumb/Client/Pancake/InstalledPancake.hpp>
#include <Crumb/Client/ReconcileFiles.hpp>
#include <Crumb/Client/ResolveFiles.hpp>
#include <Crumb/Client/SubmitChange.hpp>
#include <Crumb/Client/SyncFiles.hpp>
#include <Crumb/Client/Workspace/HaveList.hpp>
#include <Crumb/Client/Workspace/ScanWorkspace.hpp>
#include <Crumb/Common/Depot/FileAction.hpp>
#include <Crumb/Common/Depot/FileType.hpp>
#include <Crumb/Common/Protocol/PancakeMessages.hpp>
#include <Crumb/Common/Protocol/WireRecords.hpp>

namespace CR::Loaf {

/// The lowercase word for an action, such as edit or moveadd.
String ActionWord(EFileAction action);

/// Reads strings from a JSON array, leaving out anything that isn't one.
Array<String> ReadStrings(const JSONValue& value);

JSONValue StringsToJson(Span<const String> strings);

/// A type as {"name": "Binary", "binary": true, "exclusive": true}.
JSONValue FileTypeToJson(const FileType& type);

JSONValue HaveRowToJson(const HaveRow& row);
JSONValue OpenedRowToJson(const OpenedRow& row);
JSONValue FileStatusToJson(const WorkspaceFileStatus& status);
JSONValue OpenedRecordToJson(const OpenedRecord& record);
JSONValue ChangeRecordToJson(const ChangeRecord& record);
JSONValue FileRecordToJson(const FileRecord& record);
JSONValue PendingChangeToJson(const PendingChangeRecord& record);
JSONValue ShelfToJson(const ShelfRecord& record);
JSONValue ShelvedFileToJson(const ShelvedFileRecord& record);
JSONValue StackToJson(const StackRecord& record);
JSONValue PancakeToJson(const PancakeRecord& record);
JSONValue InstalledPancakeToJson(const InstalledPancake& record);
JSONValue WorkspaceRecordToJson(const WorkspaceRecord& record);
/// A sync's result; had is how many files the workspace had before it, so a caller can see what share it deletes.
JSONValue SyncResultToJson(const SyncFilesResult& result, uint64 had);
JSONValue SubmitResultToJson(const SubmitChangeResult& result);
JSONValue UploadToJson(const UploadStats& stats);
JSONValue ReconcileResultToJson(const ReconcileResult& result);
JSONValue ResolveResultToJson(const ResolveFilesResult& result);

/// Opened records as an array.
JSONValue OpenedRecordsToJson(Span<const OpenedRecord> records);

} // namespace CR::Loaf
