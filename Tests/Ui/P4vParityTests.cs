using System.Text.Json;
using Loaf.Bridge;
using Loaf.Compare;

namespace Loaf.Ui.Tests;

/// <summary>End-to-end tests covering P4V parity features across LoafCore, Crumb, and Loaf Compare.</summary>
[Collection(Sandbox.kName)]
public sealed class P4vParityTests(Sandbox sandbox)
{
	private readonly Sandbox mSandbox = sandbox;

	private string EnsureWorkspace()
	{
		_ = mSandbox;
		return Sandbox.Workspace("ada");
	}

	[Fact]
	public async Task MoveAddDescribePopulatesMoveSourceAndDiffsAgainstOldPath()
	{
		var root = EnsureWorkspace();
		var session = Sessions.Workspace(root);
		var baseName = $"ParityMove_{Guid.NewGuid():N}"[..18];
		var oldRel = $"Parity/{baseName}_Old.txt";
		var newRel = $"Parity/{baseName}_New.txt";
		var oldFull = Path.Combine(root, oldRel.Replace('/', Path.DirectorySeparatorChar));
		Directory.CreateDirectory(Path.GetDirectoryName(oldFull)!);
		File.WriteAllText(oldFull, "line one\nline two\nline three\n");

		var clAdd = await CrumbCore.Instance.Call<PendingChangeDto>(session, "ws.change.new", new { description = "Add before move" });
		await CrumbCore.Instance.Call<OpeningDto>(session, "ws.add", new { paths = new[] { oldRel }, change = clAdd.Change });
		await CrumbCore.Instance.Call<SubmitDto>(session, "ws.submit", new { change = clAdd.Change, description = "Add before move" });

		var clMove = await CrumbCore.Instance.Call<PendingChangeDto>(session, "ws.change.new", new { description = "Move and edit file" });
		await CrumbCore.Instance.Call<OpeningDto>(session, "ws.move", new { source = oldRel, target = newRel, change = clMove.Change });
		var newFull = Path.Combine(root, newRel.Replace('/', Path.DirectorySeparatorChar));
		File.WriteAllText(newFull, "line one\nline TWO edited\nline three\n");
		var submitted = await CrumbCore.Instance.Call<SubmitDto>(session, "ws.submit", new { change = clMove.Change, description = "Move and edit file" });

		var described = await CrumbCore.Instance.Call<DescribeDto>(session, "ws.describe", new { change = submitted.Change });
		var moveAdd = Assert.Single(described.Files ?? [], f => f.Action == "moveadd" && f.Path == newRel);
		Assert.Equal(oldRel, moveAdd.MoveSource);

		var versions = new WorkspaceFiles(CrumbCore.Instance, root);
		var diff = await versions.CompareRevisionAsync(moveAdd);
		Assert.Contains("line two", diff.Left.Text);
		Assert.Contains("line TWO edited", diff.Right.Text);
		Assert.Contains(oldRel, diff.LeftLabel);
	}

	[Fact]
	public async Task SubmittedChangeDescriptionCanBeEditedAndFileCanBeAnnotatedAndRolledBack()
	{
		var root = EnsureWorkspace();
		var session = Sessions.Workspace(root);
		var rel = $"Parity/Annotate_{Guid.NewGuid():N}.txt";
		var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
		Directory.CreateDirectory(Path.GetDirectoryName(full)!);
		File.WriteAllText(full, "alpha\nbeta\n");

		var p1 = await CrumbCore.Instance.Call<PendingChangeDto>(session, "ws.change.new", new { description = "Numbered add test" });
		await CrumbCore.Instance.Call<OpeningDto>(session, "ws.add", new { paths = new[] { rel }, change = p1.Change });
		var cl1 = await CrumbCore.Instance.Call<SubmitDto>(session, "ws.submit", new { change = p1.Change, description = "Initial annotate file" });

		var p2 = await CrumbCore.Instance.Call<PendingChangeDto>(session, "ws.change.new", new { description = "Second edit" });
		await CrumbCore.Instance.Call<OpeningDto>(session, "ws.checkout", new { paths = new[] { rel }, change = p2.Change });
		File.WriteAllText(full, "alpha\nbeta modified\ngamma\n");
		var cl2 = await CrumbCore.Instance.Call<SubmitDto>(session, "ws.submit", new { change = p2.Change, description = "Second edit" });

		// Edit submitted CL description
		var updated = await CrumbCore.Instance.Call<ChangeDto>(session, "ws.change.editSubmitted", new { change = cl2.Change, description = "Second edit (updated)" });
		Assert.Equal("Second edit (updated)", updated.Description);

		// Annotate file and verify per-line attribution
		var annotated = await CrumbCore.Instance.Call<AnnotateDto>(session, "ws.annotate", new { path = rel });
		Assert.False(annotated.Binary);
		Assert.Equal(3, annotated.Lines?.Count);
		Assert.Equal(cl1.Change, annotated.Lines![0].Change);
		Assert.Equal(cl2.Change, annotated.Lines![1].Change);
		Assert.Equal(cl2.Change, annotated.Lines![2].Change);

		// Rollback cl2 into a pending CL
		var pUndo = await CrumbCore.Instance.Call<PendingChangeDto>(session, "ws.change.new", new { description = "Rollback test" });
		var undone = await CrumbCore.Instance.Call<UndoDto>(session, "ws.undo", new { change = cl2.Change, paths = new[] { rel }, targetChange = pUndo.Change });
		Assert.Contains(undone.Files ?? [], f => f.Path == rel && f.Opened);
		Assert.Equal("alpha\nbeta\n", File.ReadAllText(full).Replace("\r\n", "\n"));

		// Revert and clean up pending CL
		await CrumbCore.Instance.Call<RevertDto>(session, "ws.revert", new { paths = new[] { rel } });
		await CrumbCore.Instance.Call<JsonElement>(session, "ws.change.delete", new { change = pUndo.Change });
	}

	[Fact]
	public async Task VerifySyncOptionsWorkspaceUpdateAndStreamsWorkEndToEnd()
	{
		var root = EnsureWorkspace();
		var session = Sessions.Workspace(root);
		var rel = $"Parity/Verify_{Guid.NewGuid():N}.txt";
		var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
		Directory.CreateDirectory(Path.GetDirectoryName(full)!);
		File.WriteAllText(full, "v1\n");

		var pAdd = await CrumbCore.Instance.Call<PendingChangeDto>(session, "ws.change.new", new { description = "Add verify file" });
		await CrumbCore.Instance.Call<OpeningDto>(session, "ws.add", new { paths = new[] { rel }, change = pAdd.Change });
		await CrumbCore.Instance.Call<SubmitDto>(session, "ws.submit", new { change = pAdd.Change, description = "Add verify file" });

		// Verify clean
		var clean = await CrumbCore.Instance.Call<VerifyDto>(session, "ws.verify", new { paths = new[] { rel } });
		Assert.Equal(1UL, clean.Checked);
		Assert.Empty(clean.Issues ?? []);

		// Remove from workspace (#none) and verify file is gone from disk
		await CrumbCore.Instance.Call<SyncDto>(session, "ws.sync", new { paths = new[] { rel }, none = true });
		Assert.False(File.Exists(full));

		// Sync back with force re-download
		await CrumbCore.Instance.Call<SyncDto>(session, "ws.sync", new { paths = new[] { rel }, force = true });
		Assert.True(File.Exists(full));

		// Delete and check includeDeleted in ws.depot
		var pDel = await CrumbCore.Instance.Call<PendingChangeDto>(session, "ws.change.new", new { description = "Delete verify file" });
		await CrumbCore.Instance.Call<OpeningDto>(session, "ws.delete", new { paths = new[] { rel }, change = pDel.Change });
		await CrumbCore.Instance.Call<SubmitDto>(session, "ws.submit", new { change = pDel.Change, description = "Delete verify file" });
		var depotWithDeleted = await CrumbCore.Instance.Call<DepotListingDto>(session, "ws.depot", new { includeDeleted = true });
		Assert.Contains(depotWithDeleted.Files ?? [], f => f.Path == rel && f.Action == "delete");

		// Workspace info includes view & lineEndings
		var info = await CrumbCore.Instance.Call<WorkspaceInfoDto>(session, "ws.info");
		Assert.NotEmpty(info.View ?? []);
		Assert.NotEmpty(info.LineEndings);

		// Streams: create, list, close on the server
		var serverSession = Sessions.Server(info.Server);
		var streamName = $"//Game/Parity_{Guid.NewGuid():N}"[..20];
		var created = await CrumbCore.Instance.Call<CreatedStreamDto>(serverSession, "server.createStream", new
		{
			root = streamName,
			parent = "//Game/Main",
			description = "Test branch stream",
		});
		Assert.Equal(streamName, created.Stream?.Root);

		var streams = await CrumbCore.Instance.Call<StreamListDto>(serverSession, "server.streams", new { includeClosed = false });
		Assert.Contains(streams.Streams ?? [], s => s.Root == streamName && !s.Closed);

		await CrumbCore.Instance.Call<JsonElement>(serverSession, "server.closeStream", new { root = streamName });
		var streamsAfterClose = await CrumbCore.Instance.Call<StreamListDto>(serverSession, "server.streams", new { includeClosed = false });
		Assert.DoesNotContain(streamsAfterClose.Streams ?? [], s => s.Root == streamName);
	}
}
