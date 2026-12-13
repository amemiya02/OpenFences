using OpenFences.Core;
using OpenFences.Desktop;
using OpenFences.Interop;
using OpenFences.Shell;

namespace OpenFences.Tests;

/// <summary>
/// Regression tests for:
/// 1. Same-named file dropped into a fence (replace prompt + replace/keep-both/skip + external drop replace)
/// 2. Dragging directly from a fence to Recycle Bin / desktop drop-target icons
/// 3. Updated app shortcuts on User/Public Desktop replacing fenced shortcuts
/// </summary>
public sealed class BugFixTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "OpenFencesBugTests-" + Guid.NewGuid().ToString("N"));
    private readonly string _desk, _store;
    private readonly DesktopStorage _storage;

    public BugFixTests()
    {
        _desk = Directory.CreateDirectory(Path.Combine(_root, "Desktop")).FullName;
        _store = Directory.CreateDirectory(Path.Combine(_root, "Storage")).FullName;
        _storage = new DesktopStorage(_desk, _store);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---- Bug 1: External drop replacing an already-fenced item ----------------------------

    [Fact]
    public void ArrivalMatcher_DetectsReplacedFencedItemImmediatelyWhenModified()
    {
        // Existing item "report.txt" is already stored and fenced in Fence B.
        // User drops a new "report.txt" from Explorer onto Fence A and clicks "Replace" in Windows' dialog.
        string existing = Path.Combine(_store, "report.txt");
        var before = new[] { existing };
        var matcher = new ArrivalMatcher(before, [existing], count: 1, startedAt: 0);

        // Before replacement finishes, file is unchanged: nothing matched.
        Assert.Empty(matcher.Match(before, isFenced: _ => true, now: 100, wasReplaced: _ => false));

        // Once the file on disk is overwritten (replaced), matcher detects it even though it is already fenced.
        var matched = matcher.Match(before, isFenced: _ => true, now: 200, wasReplaced: p => p.Equals(existing, StringComparison.OrdinalIgnoreCase));
        Assert.Equal([existing], matched);
        Assert.True(matcher.IsDone(now: 200));
    }

    [Fact]
    public void DesktopStorage_ReplaceItem_ReplacesFileAndSetsOldAside()
    {
        string stored = Path.Combine(_store, "report.txt");
        File.WriteAllText(stored, "old version");
        string incoming = Path.Combine(_desk, "report.txt");
        File.WriteAllText(incoming, "new version");

        var outcome = _storage.ReplaceItem(stored, incoming, out string aside);
        Assert.Equal(DesktopStorage.Outcome.Moved, outcome);
        Assert.False(File.Exists(incoming));
        Assert.Equal("new version", File.ReadAllText(stored));
        Assert.True(File.Exists(aside));
        Assert.Equal("old version", File.ReadAllText(aside));
    }

    [Fact]
    public void DesktopStorage_ReplaceItem_ReplacesFolderAndPreservesOldAside()
    {
        string stored = Directory.CreateDirectory(Path.Combine(_store, "Project.v1")).FullName;
        File.WriteAllText(Path.Combine(stored, "a.txt"), "old");
        string incoming = Directory.CreateDirectory(Path.Combine(_desk, "Project.v1")).FullName;
        File.WriteAllText(Path.Combine(incoming, "b.txt"), "new");

        var outcome = _storage.ReplaceItem(stored, incoming, out string aside);
        Assert.Equal(DesktopStorage.Outcome.Moved, outcome);
        Assert.False(Directory.Exists(incoming));
        Assert.True(File.Exists(Path.Combine(stored, "b.txt")));
        Assert.False(File.Exists(Path.Combine(stored, "a.txt")));
        Assert.True(File.Exists(Path.Combine(aside, "a.txt")));
    }

    [Fact]
    public void DesktopStorage_ReplaceItem_IncomingLocked_RollsBackCleanly()
    {
        string stored = Path.Combine(_store, "doc.txt");
        File.WriteAllText(stored, "old");
        string incoming = Path.Combine(_desk, "doc.txt");
        File.WriteAllText(incoming, "new");

        using (new FileStream(incoming, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var outcome = _storage.ReplaceItem(stored, incoming, out _);
            Assert.Equal(DesktopStorage.Outcome.InUse, outcome);
        }

        Assert.Equal("old", File.ReadAllText(stored));
        Assert.Equal("new", File.ReadAllText(incoming));
        Assert.Equal([stored], _storage.List());
    }

    // ---- Bug 2: Drag from fence directly to Recycle Bin / desktop drop-target -------------

    [Fact]
    public void DropTargetClassifier_RecycleBinDropHighlight_IsNotBareDesktop()
    {
        // Hovering over the Recycle Bin icon on Desktop SysListView32:
        // WindowFromPoint is Desktop.ListView, AND SysListView32 has LVIS_DROPHILITED set.
        Assert.False(DropTargetClassifier.IsBareDesktopRelease(
            isDesktopSurface: true,
            listViewDropHighlighted: true,
            lastDropEffect: DropEffects.Move,
            dropImageType: 2, // DROPIMAGE_MOVE
            dropInsert: "Recycle Bin",
            desktopDisplayName: "Desktop"));
    }

    [Fact]
    public void DropTargetClassifier_DropDescriptionTargetingRecycleBin_IsNotBareDesktopEvenWithoutListViewFlag()
    {
        // Even if ListView drop-highlight wasn't set, Explorer's DROPDESCRIPTION explicitly names "回收站" (not "桌面").
        Assert.False(DropTargetClassifier.IsBareDesktopRelease(
            isDesktopSurface: true,
            listViewDropHighlighted: false,
            lastDropEffect: DropEffects.Move,
            dropImageType: 2, // DROPIMAGE_MOVE
            dropInsert: "回收站",
            desktopDisplayName: "桌面"));
    }

    [Fact]
    public void DropTargetClassifier_EmptyDesktopWithDesktopDescription_IsBareDesktop()
    {
        // Dragging a stored file over empty bare desktop: Explorer sets szInsert = "桌面" (Desktop).
        Assert.True(DropTargetClassifier.IsBareDesktopRelease(
            isDesktopSurface: true,
            listViewDropHighlighted: false,
            lastDropEffect: DropEffects.Move,
            dropImageType: 2,
            dropInsert: "桌面",
            desktopDisplayName: "桌面"));
    }

    [Fact]
    public void DropTargetClassifier_EmptyDesktopWithNoEffectOrInvalidImage_IsBareDesktop()
    {
        Assert.True(DropTargetClassifier.IsBareDesktopRelease(
            isDesktopSurface: true,
            listViewDropHighlighted: false,
            lastDropEffect: DropEffects.None,
            dropImageType: 2,
            dropInsert: "回收站",
            desktopDisplayName: "桌面"));

        Assert.True(DropTargetClassifier.IsBareDesktopRelease(
            isDesktopSurface: true,
            listViewDropHighlighted: false,
            lastDropEffect: DropEffects.Move,
            dropImageType: -1, // DROPIMAGE_INVALID
            dropInsert: "回收站",
            desktopDisplayName: "桌面"));
    }

    [Fact]
    public void DropTargetClassifier_NonDesktopWindow_IsNotBareDesktop()
    {
        Assert.False(DropTargetClassifier.IsBareDesktopRelease(
            isDesktopSurface: false,
            listViewDropHighlighted: false,
            lastDropEffect: DropEffects.Move,
            dropImageType: 0,
            dropInsert: null,
            desktopDisplayName: "Desktop"));
    }

    [Fact]
    public void RealRecycleBinDropTarget_WritesDropDescriptionWithRecycleBinInsert()
    {
        // Read-only integration test against the real Windows Recycle Bin IDropTarget (DragEnter + DragOver + DragLeave; never Drop).
        string f = Path.Combine(_store, "sample.txt");
        File.WriteAllText(f, "hello");
        var pidl = Pidl.FromPath(f)!;
        nint data = ShellOps.GetDataObject([pidl], 0);
        Assert.NotEqual(0, data);
        try
        {
            var rbPidl = Pidl.FromPath("::{645FF040-5081-101B-9F08-00AA002F954E}")!;
            var target = ShellOps.GetDesktopItemDropTarget(rbPidl);
            Assert.NotNull(target);
            try
            {
                uint eff = DropEffect.Copy | DropEffect.Move | DropEffect.Link;
                var pt = new POINTL { x = 10, y = 10 };
                target.DragEnter(data, Native.MK_LBUTTON, pt, ref eff);
                target.DragOver(Native.MK_LBUTTON, pt, ref eff);
                bool hasDesc = ShellOps.TryReadDropDescription(data, out int imgType, out string insert);
                target.DragLeave();

                Assert.Equal(DropEffect.Move, eff);
                Assert.True(hasDesc, "Expected Recycle Bin IDropTarget to populate CFSTR_DROPDESCRIPTION.");
                string? deskName = ShellOps.DesktopDisplayName();
                Assert.False(string.IsNullOrWhiteSpace(insert));
                Assert.False(DropTargetClassifier.IsBareDesktopRelease(
                    isDesktopSurface: true,
                    listViewDropHighlighted: false,
                    lastDropEffect: eff,
                    dropImageType: imgType,
                    dropInsert: insert,
                    desktopDisplayName: deskName));
            }
            finally { ComHelper.Dispose(target); }
        }
        finally { System.Runtime.InteropServices.Marshal.Release(data); }
    }

    [Fact]
    public void FenceDropSource_PassesLastEffectAndAllowsDropWhenNotBareDesktop()
    {
        uint seenEffect = 999;
        var srcOverRecycleBin = new FenceDropSource(eff => { seenEffect = eff; return false; });
        srcOverRecycleBin.GiveFeedback(DropEffect.Move);
        Assert.Equal(Native.DRAGDROP_S_DROP, srcOverRecycleBin.QueryContinueDrag(0, 0));
        Assert.Equal(DropEffect.Move, seenEffect);
        Assert.False(srcOverRecycleBin.ReleasedOnDesktop);

        var srcOverBare = new FenceDropSource(_ => true);
        srcOverBare.GiveFeedback(DropEffect.Move);
        Assert.Equal(Native.DRAGDROP_S_CANCEL, srcOverBare.QueryContinueDrag(0, 0));
        Assert.True(srcOverBare.ReleasedOnDesktop);
    }

    [Fact]
    public void HasDropHighlightedItem_ReturnsFalseForNullHandle()
    {
        Assert.False(DesktopWindows.HasDropHighlightedItem(0));
    }

    [Fact]
    public void TaskDialogConfig_HasExactWin64PackedSize()
    {
        if (IntPtr.Size == 8)
            Assert.Equal(160, System.Runtime.InteropServices.Marshal.SizeOf<TASKDIALOGCONFIG>());
    }

    [Fact]
    public void ShortcutMatcher_ExcludesSystemUtilitiesAndManualShortcutCopies()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddDays(1);
        string cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "cmd.exe");
        var sysTarget = new ShortcutTarget(cmd, "");
        var fencedSys = new[]
        {
            new FencedShortcutEntry(0, 0, Path.Combine(_store, "Terminal.lnk"), Exists: true, Stored: true, t0, sysTarget, TargetExists: true),
        };
        var incomingSys = new IncomingShortcut(Path.Combine(_desk, "Command Prompt.lnk"), IsMovable: true, t1, IsNewlyAppeared: true, sysTarget);
        Assert.Null(ShortcutMatcher.FindMatch(incomingSys, fencedSys, (_, _) => (Differs: true, Locked: false), out _));

        var appTarget = new ShortcutTarget(@"C:\Apps\Tool\tool.exe", "");
        var fencedApp = new[]
        {
            new FencedShortcutEntry(0, 0, Path.Combine(_store, "Tool.lnk"), Exists: true, Stored: true, t0, appTarget, TargetExists: true),
        };
        var manualCopy = new IncomingShortcut(Path.Combine(_desk, "tool.exe - Shortcut.lnk"), IsMovable: true, t1, IsNewlyAppeared: true, appTarget);
        Assert.Null(ShortcutMatcher.FindMatch(manualCopy, fencedApp, (_, _) => (Differs: true, Locked: false), out _));
    }

    [Fact]
    public void DesktopStorage_TryContentDiffers_ReportsLockedWhenFileInUse()
    {
        string a = Path.Combine(_store, "a.lnk");
        string b = Path.Combine(_desk, "a.lnk");
        File.WriteAllText(a, "old");
        File.WriteAllText(b, "new");
        using (new FileStream(b, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(DesktopStorage.TryContentDiffers(a, b, out bool locked));
            Assert.True(locked);
        }
        Assert.True(DesktopStorage.TryContentDiffers(a, b, out bool lockedAfter));
        Assert.False(lockedAfter);
    }

    // ---- Bug 3: Updated app shortcuts replacing fenced shortcuts --------------------------

    [Fact]
    public void ShortcutMatcher_SameNameIdenticalBytesButNewerWriteTime_MatchesAsUpdate()
    {
        // E.g. Steam .url shortcut or Electron/launcher .lnk recreated by updater with identical bytes.
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddMinutes(5);
        var fenced = new[]
        {
            new FencedShortcutEntry(0, 0, Path.Combine(_store, "Discord.lnk"), Exists: true, Stored: true, t0, null, TargetExists: true),
        };
        var incoming = new IncomingShortcut(Path.Combine(_desk, "Discord.lnk"), IsMovable: true, t1, IsNewlyAppeared: true, null);

        var match = ShortcutMatcher.FindMatch(incoming, fenced, (_, _) => (Differs: false, Locked: false), out bool locked);
        Assert.False(locked);
        Assert.NotNull(match);
        Assert.Equal(ShortcutMatchKind.SameName, match.Value.Kind);
    }

    [Fact]
    public void ShortcutMatcher_SameNameIdenticalBytesAndSameWriteTime_TreatedAsPastedCopy()
    {
        // Explorer Ctrl+C / Ctrl+V preserves LastWriteTimeUtc and bytes: must NOT absorb.
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var fenced = new[]
        {
            new FencedShortcutEntry(0, 0, Path.Combine(_store, "App.lnk"), Exists: true, Stored: true, t0, null, TargetExists: true),
        };
        var incoming = new IncomingShortcut(Path.Combine(_desk, "App.lnk"), IsMovable: true, t0, IsNewlyAppeared: true, null);

        var match = ShortcutMatcher.FindMatch(incoming, fenced, (_, _) => (Differs: false, Locked: false), out bool locked);
        Assert.False(locked);
        Assert.Null(match);
    }

    [Fact]
    public void ShortcutMatcher_PublicDesktopIncoming_MatchesStoredFencedShortcut()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddHours(1);
        var fenced = new[]
        {
            new FencedShortcutEntry(0, 2, Path.Combine(_store, "QQ.lnk"), Exists: true, Stored: true, t0, null, TargetExists: true),
        };
        var incoming = new IncomingShortcut(@"C:\Users\Public\Desktop\QQ.lnk", IsMovable: false, t1, IsNewlyAppeared: true, null);

        var match = ShortcutMatcher.FindMatch(incoming, fenced, (_, _) => (Differs: true, Locked: false), out bool locked);
        Assert.False(locked);
        Assert.NotNull(match);
        Assert.Equal(ShortcutMatchKind.SameName, match.Value.Kind);
        Assert.Equal(2, match.Value.Existing.ItemIndex);
    }

    [Fact]
    public void ShortcutMatcher_DeadPublicDesktopEntry_MatchesNewUserDesktopShortcut()
    {
        var t1 = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var fenced = new[]
        {
            new FencedShortcutEntry(0, 1, @"C:\Users\Public\Desktop\LocalSend.lnk", Exists: false, Stored: false, default, null, TargetExists: false),
        };
        var incoming = new IncomingShortcut(Path.Combine(_desk, "LocalSend.lnk"), IsMovable: true, t1, IsNewlyAppeared: true, null);

        var match = ShortcutMatcher.FindMatch(incoming, fenced, (_, _) => (Differs: false, Locked: false), out bool locked);
        Assert.False(locked);
        Assert.NotNull(match);
        Assert.Equal(ShortcutMatchKind.SameName, match.Value.Kind);
    }

    [Fact]
    public void ShortcutMatcher_VersionBumpedShortcut_MatchesWhenSameTargetOrOldDeleted()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddDays(1);
        var target = new ShortcutTarget(@"C:\Program Files (x86)\AOMEI Partition Assistant\PartAssist.exe", "");
        var fenced = new[]
        {
            new FencedShortcutEntry(0, 0, Path.Combine(_store, "AOMEI Partition Assistant 11.0.0.lnk"), Exists: true, Stored: true, t0, target, TargetExists: true),
        };
        var incoming = new IncomingShortcut(@"C:\Users\Public\Desktop\AOMEI Partition Assistant 11.1.0.lnk", IsMovable: false, t1, IsNewlyAppeared: true, target);

        var match = ShortcutMatcher.FindMatch(incoming, fenced, (_, _) => (Differs: true, Locked: false), out bool locked);
        Assert.False(locked);
        Assert.NotNull(match);
        Assert.Equal(ShortcutMatchKind.VersionUpgrade, match.Value.Kind);
    }

    [Fact]
    public void ShortcutMatcher_RenamedShortcut_MatchesNewlyAppearedSameTarget()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddDays(1);
        var target = new ShortcutTarget(@"C:\Users\me\AppData\Local\Programs\Microsoft VS Code\Code.exe", "");
        var fenced = new[]
        {
            new FencedShortcutEntry(0, 0, Path.Combine(_store, "VSCode.lnk"), Exists: true, Stored: true, t0, target, TargetExists: true),
        };
        var incoming = new IncomingShortcut(Path.Combine(_desk, "Visual Studio Code.lnk"), IsMovable: true, t1, IsNewlyAppeared: true, target);

        var match = ShortcutMatcher.FindMatch(incoming, fenced, (_, _) => (Differs: true, Locked: false), out bool locked);
        Assert.False(locked);
        Assert.NotNull(match);
        Assert.Equal(ShortcutMatchKind.SameTarget, match.Value.Kind);

        // Pre-existing desktop shortcut at startup (IsNewlyAppeared == false) must NOT be stolen.
        var preExisting = incoming with { IsNewlyAppeared = false };
        Assert.Null(ShortcutMatcher.FindMatch(preExisting, fenced, (_, _) => (Differs: true, Locked: false), out _));

        // Different arguments (e.g. second browser profile) must NOT match.
        var otherProfile = incoming with { Target = target with { Arguments = "--profile-directory=\"Profile 2\"" } };
        Assert.Null(ShortcutMatcher.FindMatch(otherProfile, fenced, (_, _) => (Differs: true, Locked: false), out _));
    }

    [Fact]
    public void ShortcutMatcher_LockedIncomingFile_SignalsRetry()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var fenced = new[]
        {
            new FencedShortcutEntry(0, 0, Path.Combine(_store, "WeChat.lnk"), Exists: true, Stored: true, t0, null, TargetExists: true),
        };
        var incoming = new IncomingShortcut(Path.Combine(_desk, "WeChat.lnk"), IsMovable: true, t0, IsNewlyAppeared: true, null);

        var match = ShortcutMatcher.FindMatch(incoming, fenced, (_, _) => (Differs: false, Locked: true), out bool locked);
        Assert.Null(match);
        Assert.True(locked);
    }

    [Theory]
    [InlineData("AOMEI Partition Assistant 11.0.0", "AOMEI Partition Assistant")]
    [InlineData("Blender 4.2", "Blender")]
    [InlineData("IntelliJ IDEA 2025.3.1", "IntelliJ IDEA")]
    [InlineData("App v2.0", "App")]
    [InlineData("Photoshop 2026", "Photoshop")]
    [InlineData("PotPlayer 64 bit", null)]
    [InlineData("7-Zip", null)]
    [InlineData("Windows 11", null)]
    public void ShortcutMatcher_StripVersionSuffix_ParsesExpectedNames(string stem, string? expected) =>
        Assert.Equal(expected, ShortcutMatcher.StripVersionSuffix(stem));

    [Fact]
    public void ShellOps_ReadShortcutTarget_ReadsRealLnkAndUrlFiles()
    {
        string exe = Path.Combine(_root, "FakeApp.exe");
        File.WriteAllText(exe, "");
        string lnk = Path.Combine(_desk, "FakeApp.lnk");
        ShellOps.CreateShortcutForTest(lnk, exe, "--flag 1");

        var lnkTarget = ShellOps.ReadShortcutTarget(lnk);
        Assert.NotNull(lnkTarget);
        Assert.Equal(exe, lnkTarget.Value.TargetPath, ignoreCase: true);
        Assert.Equal("--flag 1", lnkTarget.Value.Arguments);

        string url = Path.Combine(_desk, "SteamGame.url");
        File.WriteAllText(url, "[InternetShortcut]\r\nURL=steam://rungameid/12345\r\n");
        var urlTarget = ShellOps.ReadShortcutTarget(url);
        Assert.NotNull(urlTarget);
        Assert.Equal("steam://rungameid/12345", urlTarget.Value.TargetPath);
        Assert.Equal("", urlTarget.Value.Arguments);

        // Exclusive lock reports locked=true so caller retries instead of giving up.
        using (new FileStream(url, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(ShellOps.ReadShortcutTarget(url, out bool urlLocked));
            Assert.True(urlLocked);
        }
    }

    [Fact]
    public void ShortcutMatcher_VersionUpgradeMatchesWhenOldShortcutDeleted()
    {
        var t1 = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var fenced = new[]
        {
            new FencedShortcutEntry(0, 0, @"C:\Users\Public\Desktop\AOMEI Partition Assistant 11.0.0.lnk", Exists: false, Stored: false, default, null, TargetExists: false),
        };
        var incoming = new IncomingShortcut(@"C:\Users\Public\Desktop\AOMEI Partition Assistant 11.1.0.lnk", IsMovable: false, t1, IsNewlyAppeared: true, null);
        var match = ShortcutMatcher.FindMatch(incoming, fenced, (_, _) => (Differs: false, Locked: false), out _);
        Assert.NotNull(match);
        Assert.Equal(ShortcutMatchKind.VersionUpgrade, match.Value.Kind);
    }

    [Fact]
    public void ShortcutMatcher_DuplicateCounterInStorageMatchesNewDesktopShortcutWithSameTarget()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var target = new ShortcutTarget(@"C:\Program Files\Tencent\WeChat\WeChat.exe", "");
        var fenced = new[]
        {
            new FencedShortcutEntry(0, 0, Path.Combine(_store, "WeChat (2).lnk"), Exists: true, Stored: true, t0, target, TargetExists: true),
        };
        var incoming = new IncomingShortcut(Path.Combine(_desk, "WeChat.lnk"), IsMovable: true, t0, IsNewlyAppeared: false, target);
        var match = ShortcutMatcher.FindMatch(incoming, fenced, (_, _) => (Differs: false, Locked: false), out _);
        Assert.NotNull(match);
        Assert.Equal(ShortcutMatchKind.SameTarget, match.Value.Kind);
    }

    // ---- Bug 4 (v0.1.7): SetAside SHCNE_RENAMEITEM hijacking fence entry to "(old)" -------

    [Fact]
    public void ShellRenameGuard_SuppressesInternalAsideRenamesEvenOnDuplicateEvents()
    {
        var guard = new ShellRenameGuard();
        string stored = Path.Combine(_store, "Telegram.lnk");
        string aside = Path.Combine(_store, "Telegram (old).lnk");
        File.WriteAllText(stored, "updated");

        guard.Suppress(stored, aside, nowMs: 1000);

        // Both InterruptLevel and ShellLevel notifications for the same SetAside rename must be ignored.
        Assert.False(guard.ShouldFollow(stored, aside, exists: DesktopStorage.Exists, nowMs: 1050));
        Assert.False(guard.ShouldFollow(stored, aside, exists: DesktopStorage.Exists, nowMs: 1100));

        // Even after suppression expires, a stale rename where original still exists and destination is gone is ignored.
        Assert.False(guard.ShouldFollow(stored, aside, exists: DesktopStorage.Exists, nowMs: 60_000));
    }

    [Fact]
    public void ShellRenameGuard_AllowsGenuineSameFolderRenameAndRejectsCrossFolderMove()
    {
        var guard = new ShellRenameGuard();
        string oldPath = Path.Combine(_store, "old.txt");
        string newPath = Path.Combine(_store, "new.txt");
        File.WriteAllText(newPath, "renamed");

        Assert.True(guard.ShouldFollow(oldPath, newPath, exists: DesktopStorage.Exists, nowMs: 1000));

        string otherDir = Path.Combine(_desk, "new.txt");
        File.WriteAllText(otherDir, "moved");
        Assert.False(guard.ShouldFollow(oldPath, otherDir, exists: DesktopStorage.Exists, nowMs: 1000));
    }

    [Fact]
    public void DesktopStorage_SetAside_UsesCleanOldNameAndReportsInternalRename()
    {
        string stored = Path.Combine(_store, "Telegram.lnk");
        File.WriteAllText(stored, "v1");
        var recorded = new List<(string From, string To)>();
        _storage.OnInternalRename = (from, to) => recorded.Add((from, to));

        var outcome = _storage.SetAside(stored, out string aside);
        Assert.Equal(DesktopStorage.Outcome.Moved, outcome);
        Assert.Equal(Path.Combine(_store, "Telegram (old).lnk"), aside);
        Assert.Equal([(stored, aside)], recorded);

        // Rollback via RestoreAside also reports the reverse internal rename.
        Assert.True(_storage.RestoreAside(aside, stored));
        Assert.Equal([(stored, aside), (aside, stored)], recorded);
        Assert.True(File.Exists(stored));
        Assert.False(File.Exists(aside));
    }

    [Theory]
    [InlineData(@"C:\Store\Telegram (old) (2).lnk", @"C:\Store\Telegram.lnk")]
    [InlineData(@"C:\Store\Telegram (old).lnk", @"C:\Store\Telegram.lnk")]
    [InlineData(@"C:\Store\My Folder (old)", @"C:\Store\My Folder")]
    [InlineData(@"C:\Store\My Folder (old) (3)", @"C:\Store\My Folder")]
    [InlineData(@"C:\Store\Telegram.lnk", null)]
    [InlineData(@"C:\Store\old.lnk", null)]
    [InlineData(@"C:\Store\App (2).lnk", null)]
    public void DesktopStorage_TryStripAsideSuffix_ExtractsOriginalPath(string path, string? expected)
    {
        bool ok = DesktopStorage.TryStripAsideSuffix(path, out string original);
        Assert.Equal(expected is not null, ok);
        if (expected is not null) Assert.Equal(expected, original);
    }

    [Fact]
    public void DesktopStorage_RepairCorruptedAsideEntries_HealsBothInStorageAndEjectedToDesktop()
    {
        // Case 1: file still sits unclaimed in storage while layout entry was hijacked to "(old) (2)".
        string inStore = Path.Combine(_store, "Telegram.lnk");
        File.WriteAllText(inStore, "updated");
        var fence1 = new List<string> { Path.Combine(_store, "Telegram (old) (2).lnk") };
        int healed1 = _storage.RepairCorruptedAsideEntries([fence1]);
        Assert.Equal(1, healed1);
        Assert.Equal([inStore], fence1);

        // Case 2: file was already ejected to Desktop on a prior boot while layout still has "(old) (2)".
        string onDesk = Path.Combine(_desk, "Discord.lnk");
        File.WriteAllText(onDesk, "ejected");
        var fence2 = new List<string> { Path.Combine(_store, "Discord (old) (2).lnk") };
        int healed2 = _storage.RepairCorruptedAsideEntries([fence2]);
        Assert.Equal(1, healed2);
        Assert.Equal([onDesk], fence2);
    }

    // ---- Bug 5 (v0.1.7): Self-updater failing on locked .old backup -----------------------

    [Fact]
    public void Updater_SwapExecutable_SucceedsWhenDefaultOldBackupIsLocked()
    {
        string appDir = Directory.CreateDirectory(Path.Combine(_root, "App")).FullName;
        string current = Path.Combine(appDir, "OpenFences.exe");
        string lockedOld = current + ".old";
        string staged = Path.Combine(_root, "staged.exe");
        File.WriteAllText(current, "v0.1.6");
        File.WriteAllText(lockedOld, "v0.1.5-locked");
        File.WriteAllText(staged, "v0.1.7");

        using (new FileStream(lockedOld, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            bool ok = OpenFences.App.Updater.SwapExecutable(current, staged, out string backup);
            Assert.True(ok);
            Assert.Equal("v0.1.7", File.ReadAllText(current));
            Assert.Equal(current + ".old.2", backup);
            Assert.Equal("v0.1.6", File.ReadAllText(backup));
        }
    }

    [Fact]
    public void Updater_SwapExecutable_RollsBackWhenStagedMissing()
    {
        string appDir = Directory.CreateDirectory(Path.Combine(_root, "AppRollback")).FullName;
        string current = Path.Combine(appDir, "OpenFences.exe");
        File.WriteAllText(current, "v0.1.6");

        bool ok = OpenFences.App.Updater.SwapExecutable(current, Path.Combine(_root, "missing.exe"), out _);
        Assert.False(ok);
        Assert.Equal("v0.1.6", File.ReadAllText(current));
        Assert.False(File.Exists(current + ".old"));
    }

    [Fact]
    public void Updater_CleanupBackups_RemovesAllUnlockedOldFiles()
    {
        string appDir = Directory.CreateDirectory(Path.Combine(_root, "AppClean")).FullName;
        string current = Path.Combine(appDir, "OpenFences.exe");
        File.WriteAllText(current, "v0.1.7");
        File.WriteAllText(current + ".old", "v0.1.5");
        File.WriteAllText(current + ".old.2", "v0.1.6");
        string locked = current + ".old.3";
        File.WriteAllText(locked, "locked");

        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            OpenFences.App.Updater.CleanupBackups(current);
            Assert.True(File.Exists(current));
            Assert.False(File.Exists(current + ".old"));
            Assert.False(File.Exists(current + ".old.2"));
            Assert.True(File.Exists(locked));
        }

        OpenFences.App.Updater.CleanupBackups(current);
        Assert.False(File.Exists(locked));
    }

    // ---- Bug 6: Stale cached icon when shortcut target exe or icon file changes -----------

    [Fact]
    public void IconCache_InvalidatesShortcutWhenTargetExeChangesWithoutTouchingLnk()
    {
        string exe = Path.Combine(_root, "hayaki.exe");
        File.WriteAllText(exe, "old-exe");
        string lnk = Path.Combine(_store, "Hayaki.lnk");
        ShellOps.CreateShortcutForTest(lnk, exe);

        string cachePath = Path.Combine(_root, "iconcache.bin");
        var px = new IconPixels(2, 2, Enumerable.Repeat((byte)42, 16).ToArray());
        IconCache.Load(cachePath).Save([(lnk, 48, px)]);
        Assert.NotNull(IconCache.Load(cachePath).Get(lnk, 48));

        // Simulate Hayaki updating its exe (new embedded icon) without modifying Hayaki.lnk itself.
        File.WriteAllText(exe, "new-exe-with-updated-icon");
        File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddSeconds(5));

        Assert.Null(IconCache.Load(cachePath).Get(lnk, 48));
    }

    [Fact]
    public void IconCache_InvalidatesShortcutWhenCustomIconFileChanges()
    {
        string exe = Path.Combine(_root, "app.exe");
        string ico = Path.Combine(_root, "app.ico");
        File.WriteAllText(exe, "exe");
        File.WriteAllText(ico, "old-ico");
        string lnk = Path.Combine(_store, "App.lnk");
        ShellOps.CreateShortcutForTest(lnk, exe, "", ico);

        string cachePath = Path.Combine(_root, "iconcache2.bin");
        var px = new IconPixels(2, 2, Enumerable.Repeat((byte)7, 16).ToArray());
        IconCache.Load(cachePath).Save([(lnk, 48, px)]);
        Assert.NotNull(IconCache.Load(cachePath).Get(lnk, 48));

        File.WriteAllText(ico, "new-ico-bytes");
        File.SetLastWriteTimeUtc(ico, DateTime.UtcNow.AddSeconds(5));

        Assert.Null(IconCache.Load(cachePath).Get(lnk, 48));
    }

    [Fact]
    public void Renderer_ForgetIconIsCaseInsensitiveAndForgetAllIconsClearsCache()
    {
        using var r = new OpenFences.Rendering.Renderer();
        var px = new IconPixels(2, 2, Enumerable.Repeat((byte)1, 16).ToArray());
        string key = Path.Combine(_store, "Hayaki.lnk");
        r.AddIcon(key, 48, px);
        Assert.True(r.HasIcon(key.ToLowerInvariant(), 48));

        r.ForgetIcon(key.ToUpperInvariant());
        Assert.False(r.HasIcon(key, 48));

        r.AddIcon(key, 48, px);
        r.AddIcon(Path.Combine(_store, "Other.lnk"), 48, px);
        r.ForgetAllIcons();
        Assert.False(r.HasIcon(key, 48));
        Assert.False(r.HasIcon(Path.Combine(_store, "Other.lnk"), 48));
    }

    // ---- Bug 7: Windows in-process shell icon cache returning stale bitmap after exe update ----

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void IconLoader_ShortcutIconReflectsUpdatedExeInSameProcess()
    {
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string exeA = Path.Combine(winDir, "System32", "cmd.exe");
        string exeB = Path.Combine(winDir, "regedit.exe");
        Assert.True(File.Exists(exeA) && File.Exists(exeB));

        string appExe = Path.Combine(_root, "TestApp.exe");
        File.Copy(exeA, appExe, overwrite: true);

        string lnk1 = Path.Combine(_store, "TestApp.lnk");
        string lnk2 = Path.Combine(_desk, "TestApp.lnk");
        ShellOps.CreateShortcutForTest(lnk1, appExe);
        ShellOps.CreateShortcutForTest(lnk2, appExe);

        RunOnSta(() =>
        {
            var before = IconLoader.Load(Pidl.FromPath(lnk1)!, 48);
            Assert.NotNull(before);
            Assert.Equal(48, before!.Width);
            Assert.Equal(48, before.Height);

            // Simulate the app updating its executable in place while OpenFences stays running.
            File.Copy(exeB, appExe, overwrite: true);

            var afterExisting = IconLoader.Load(Pidl.FromPath(lnk1)!, 48);
            var afterNewLnk = IconLoader.Load(Pidl.FromPath(lnk2)!, 48);
            var refB = IconLoader.Load(Pidl.FromPath(exeB)!, 48);

            Assert.NotNull(afterExisting);
            Assert.NotNull(afterNewLnk);
            Assert.NotNull(refB);
            Assert.False(before.Bgra.AsSpan().SequenceEqual(afterExisting!.Bgra),
                "Expected updated exe icon, but got stale cached bitmap for existing shortcut.");
            Assert.False(before.Bgra.AsSpan().SequenceEqual(afterNewLnk!.Bgra),
                "Expected updated exe icon, but got stale cached bitmap for newly fenced shortcut.");
            Assert.True(refB!.Bgra.AsSpan().SequenceEqual(afterExisting.Bgra));
            Assert.True(refB.Bgra.AsSpan().SequenceEqual(afterNewLnk.Bgra));
        });
    }

    [Fact]
    public void IconLoader_DirectExeCustomIconLocationAndUrlReflectInPlaceUpdate()
    {
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string exeA = Path.Combine(winDir, "System32", "cmd.exe");
        string exeB = Path.Combine(winDir, "regedit.exe");

        string directExe = Path.Combine(_store, "Direct.exe");
        string customIconSrc = Path.Combine(_root, "custom_icon.exe");
        string dummyTarget = Path.Combine(_root, "launcher.exe");
        File.Copy(exeA, directExe, overwrite: true);
        File.Copy(exeA, customIconSrc, overwrite: true);
        File.Copy(exeA, dummyTarget, overwrite: true);

        string customLnk = Path.Combine(_store, "CustomIcon.lnk");
        ShellOps.CreateShortcutForTest(customLnk, dummyTarget, "", customIconSrc);

        string url = Path.Combine(_store, "Game.url");
        File.WriteAllText(url, $"[InternetShortcut]\r\nURL=https://example.com/\r\nIconFile={customIconSrc}\r\nIconIndex=0\r\n");

        string plainTxt = Path.Combine(_store, "notes.txt");
        File.WriteAllText(plainTxt, "hello");

        RunOnSta(() =>
        {
            var directBefore = IconLoader.Load(Pidl.FromPath(directExe)!, 48);
            var customBefore = IconLoader.Load(Pidl.FromPath(customLnk)!, 48);
            var urlBefore = IconLoader.Load(Pidl.FromPath(url)!, 48);
            Assert.NotNull(directBefore);
            Assert.NotNull(customBefore);
            Assert.NotNull(urlBefore);

            File.Copy(exeB, directExe, overwrite: true);
            File.Copy(exeB, customIconSrc, overwrite: true);

            var directAfter = IconLoader.Load(Pidl.FromPath(directExe)!, 48);
            var customAfter = IconLoader.Load(Pidl.FromPath(customLnk)!, 48);
            var urlAfter = IconLoader.Load(Pidl.FromPath(url)!, 48);
            var txtIcon = IconLoader.Load(Pidl.FromPath(plainTxt)!, 48);

            Assert.NotNull(directAfter);
            Assert.NotNull(customAfter);
            Assert.NotNull(urlAfter);
            Assert.NotNull(txtIcon); // non-exe/ico/shortcut still falls back to IShellItemImageFactory

            Assert.False(directBefore!.Bgra.AsSpan().SequenceEqual(directAfter!.Bgra));
            Assert.False(customBefore!.Bgra.AsSpan().SequenceEqual(customAfter!.Bgra));
            Assert.False(urlBefore!.Bgra.AsSpan().SequenceEqual(urlAfter!.Bgra));
        });
    }

    [Fact]
    public void IconLoader_RespectsShortcutIconIndexAndOutputsValidPremultipliedBgra()
    {
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string shell32 = Path.Combine(winDir, "System32", "shell32.dll");
        string cmd = Path.Combine(winDir, "System32", "cmd.exe");
        Assert.True(File.Exists(shell32) && File.Exists(cmd));

        string lnkIdx0 = Path.Combine(_store, "ShellIdx0.lnk");
        string lnkResId = Path.Combine(_store, "ShellRes154.lnk");
        ShellOps.CreateShortcutForTest(lnkIdx0, cmd, "", shell32, iconIndex: 0);
        ShellOps.CreateShortcutForTest(lnkResId, cmd, "", shell32, iconIndex: -154);

        var t0 = ShellOps.ReadShortcutTarget(lnkIdx0);
        var t154 = ShellOps.ReadShortcutTarget(lnkResId);
        Assert.NotNull(t0);
        Assert.NotNull(t154);
        Assert.Equal(0, t0!.Value.IconIndex);
        Assert.Equal(-154, t154!.Value.IconIndex);

        string url = Path.Combine(_store, "ShellUrl.url");
        File.WriteAllText(url, $"[InternetShortcut]\r\nURL=https://example.com/\r\nIconFile={shell32}\r\nIconIndex=-154\r\n");
        var tUrl = ShellOps.ReadShortcutTarget(url);
        Assert.NotNull(tUrl);
        Assert.Equal(-154, tUrl!.Value.IconIndex);

        RunOnSta(() =>
        {
            var px0 = IconLoader.Load(Pidl.FromPath(lnkIdx0)!, 48);
            var px154 = IconLoader.Load(Pidl.FromPath(lnkResId)!, 48);
            var pxUrl = IconLoader.Load(Pidl.FromPath(url)!, 48);
            Assert.NotNull(px0);
            Assert.NotNull(px154);
            Assert.NotNull(pxUrl);

            Assert.False(px0!.Bgra.AsSpan().SequenceEqual(px154!.Bgra));
            Assert.True(px154.Bgra.AsSpan().SequenceEqual(pxUrl!.Bgra));

            // Every extracted icon must be valid premultiplied BGRA (no channel exceeds alpha).
            foreach (var px in new[] { px0, px154, pxUrl })
            {
                bool anyOpaque = false, anyTransparent = false;
                for (int i = 0; i < px.Bgra.Length; i += 4)
                {
                    byte b = px.Bgra[i], g = px.Bgra[i + 1], r = px.Bgra[i + 2], a = px.Bgra[i + 3];
                    Assert.True(b <= a && g <= a && r <= a, $"Non-premultiplied pixel ({b},{g},{r},{a})");
                    if (a == 255) anyOpaque = true;
                    if (a == 0) anyTransparent = true;
                }
                Assert.True(anyOpaque);
                Assert.True(anyTransparent);
            }
        });
    }
}
