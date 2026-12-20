using System.Runtime.InteropServices;

namespace Loaf.Bridge;

/// <summary>The C API of loafcore.dll, as LoafCore.h declares it.</summary>
internal static unsafe partial class Native
{
	private const string Library = "loafcore";

	[LibraryImport(Library)]
	public static partial int LoafStart(delegate* unmanaged<nint, void> wake, nint user);

	[LibraryImport(Library)]
	public static partial void LoafStop();

	[LibraryImport(Library)]
	public static partial int LoafSend(byte* request, nuint length);

	[LibraryImport(Library)]
	public static partial void LoafCancel(ulong id);

	[LibraryImport(Library)]
	public static partial byte* LoafPoll();

	[LibraryImport(Library)]
	public static partial void LoafFree(byte* text);
}
