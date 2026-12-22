using System;
using System.IO;
using DeskPane.Core;
using DeskPane.Services;
using Xunit;

namespace DeskPane.Tests;

public class FolderAndRulesTests
{
    [Fact]
    public void FolderScanner_SortsFoldersFirstAndNaturally()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DeskPaneTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "ZFolder"));
            File.WriteAllText(Path.Combine(dir, "file10.txt"), "a");
            File.WriteAllText(Path.Combine(dir, "file2.txt"), "b");
            File.WriteAllText(Path.Combine(dir, "file1.txt"), "c");

            var (exists, items) = FolderScanner.Scan(dir, SortMode.Name);
            Assert.True(exists);
            Assert.Equal(4, items.Count);
            Assert.Equal("ZFolder", items[0].FileName);
            Assert.Equal("file1.txt", items[1].FileName);
            Assert.Equal("file2.txt", items[2].FileName);
            Assert.Equal("file10.txt", items[3].FileName);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FolderScanner_NonExistentFolderReturnsFalse()
    {
        var (exists, items) = FolderScanner.Scan(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), SortMode.Name);
        Assert.False(exists);
        Assert.Empty(items);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("bad:name.txt", true)]
    [InlineData("CON.txt", true)]
    [InlineData("trailing.", true)]
    [InlineData("valid_name-1.txt", false)]
    public void FileNameRules_ValidatesCorrectly(string input, bool expectError)
    {
        var err = FileNameRules.Validate(input);
        Assert.Equal(expectError, err != null);
    }

    [Fact]
    public void DisplayNames_HidesShortcutExtension()
    {
        Assert.Equal("Chrome", DisplayNames.For("Chrome.lnk", isFolder: false));
        Assert.Equal("My.Folder.lnk", DisplayNames.For("My.Folder.lnk", isFolder: true));

        var (editable, preserved, sel) = DisplayNames.SplitForRename("Briar - Chrome.lnk", isFolder: false);
        Assert.Equal("Briar - Chrome", editable);
        Assert.Equal(".lnk", preserved);
        Assert.Equal("Briar - Chrome".Length, sel);
    }
}
