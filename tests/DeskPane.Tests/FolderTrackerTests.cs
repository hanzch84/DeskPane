using System;
using System.IO;
using DeskPane.Interop;
using Xunit;

namespace DeskPane.Tests;

public class FolderTrackerTests
{
    [Fact]
    public void FolderTracker_AutomaticallyResolvesMovedAndRenamedFolderOnNtfs()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "DeskPaneTrackerTest_" + Guid.NewGuid().ToString("N"));
        var src = Path.Combine(baseDir, "OriginalFolder");
        var subTarget = Path.Combine(baseDir, "NestedTarget");
        var dst = Path.Combine(subTarget, "MovedAndRenamed");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(subTarget);
        File.WriteAllText(Path.Combine(src, "sample.txt"), "hello");

        try
        {
            bool captured = FolderTracker.TryCaptureIdentity(src, out var root, out var serial, out var fileId);
            Assert.True(captured);
            Assert.NotEmpty(root);
            Assert.NotEqual(0u, serial);
            Assert.NotEqual(0UL, fileId);

            // Simulate user moving & renaming the folder in Explorer on the same drive.
            Directory.Move(src, dst);
            Assert.False(Directory.Exists(src));

            bool resolved = FolderTracker.TryResolveMovedFolder(root, serial, fileId, out var foundPath);
            Assert.True(resolved);
            Assert.Equal(Path.GetFullPath(dst), Path.GetFullPath(foundPath), ignoreCase: true);
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public void FolderTracker_HelpersWorkCorrectly()
    {
        Assert.Equal(@"C:\Users\test\Folder", FolderTracker.NormalizeWin32Path(@"\\?\C:\Users\test\Folder"));
        Assert.Equal(@"\\server\share\dir", FolderTracker.NormalizeWin32Path(@"\\?\UNC\server\share\dir"));
        Assert.True(FolderTracker.IsInRecycleBin(@"C:\$Recycle.Bin\S-1-5-21-123\folder"));
        Assert.False(FolderTracker.IsInRecycleBin(@"C:\Users\test\Desktop\folder"));

        // Protected system folders must never be offered for vault move.
        Assert.False(FolderTracker.CanMoveToVault(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)));
        Assert.False(FolderTracker.CanMoveToVault(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)));
        Assert.False(FolderTracker.CanMoveToVault(@"C:\"));
    }
}
