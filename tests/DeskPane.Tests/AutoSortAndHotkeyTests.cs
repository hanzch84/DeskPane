using System.Collections.Generic;
using DeskPane.Core;
using DeskPane.Services;
using Xunit;

namespace DeskPane.Tests;

public class AutoSortAndHotkeyTests
{
    [Fact]
    public void AutoSort_MatchesByExtensionAndPriority()
    {
        var rules = new List<AutoSortRule>
        {
            new() { Name = "Screenshots", Extensions = ".png", NameContains = "screenshot", TargetFolder = @"C:\Shots" },
            new() { Name = "Images", Extensions = "png, jpg, .webp", TargetFolder = @"C:\Images" },
        };

        var shot = AutoSortEngine.MatchRule(@"C:\Desktop\Screenshot_01.png", rules);
        Assert.NotNull(shot);
        Assert.Equal("Screenshots", shot!.Name);

        var photo = AutoSortEngine.MatchRule(@"C:\Desktop\vacation.JPG", rules);
        Assert.NotNull(photo);
        Assert.Equal("Images", photo!.Name);
    }

    [Fact]
    public void AutoSort_IgnoresDisabledRulesAndTemporaryDownloads()
    {
        var rules = new List<AutoSortRule>
        {
            new() { Name = "Disabled", Enabled = false, Extensions = ".zip", TargetFolder = @"C:\Zips" },
            new() { Name = "AllTemp", Enabled = true, Extensions = ".crdownload", TargetFolder = @"C:\Tmp" },
        };

        Assert.Null(AutoSortEngine.MatchRule(@"C:\Desktop\archive.zip", rules));
        Assert.Null(AutoSortEngine.MatchRule(@"C:\Desktop\file.crdownload", rules));
    }

    [Theory]
    [InlineData("Ctrl+Alt+H", true)]
    [InlineData("Alt+Space", true)]
    [InlineData("Ctrl+Shift+F5", true)]
    [InlineData("H", false)]
    [InlineData("Ctrl+", false)]
    [InlineData("Unknown+H", false)]
    public void HotkeyParser_ParsesValidAndInvalidCombos(string input, bool expected)
    {
        bool ok = HotkeyParser.TryParse(input, out var mod, out var vk);
        Assert.Equal(expected, ok);
        if (expected)
        {
            Assert.NotEqual(0u, mod);
            Assert.NotEqual(0u, vk);
        }
    }

    [Fact]
    public void ShellRegistration_ParsesAddPaneCliArg()
    {
        Assert.Equal(@"C:\Users\redcu\Projects",
            DeskPane.Interop.ShellRegistration.ParseAddPaneArg(new[] { "--add-pane", @"C:\Users\redcu\Projects\" }));
        Assert.Equal(@"C:\",
            DeskPane.Interop.ShellRegistration.ParseAddPaneArg(new[] { "--add-pane", @"C:\" }));
        Assert.Null(DeskPane.Interop.ShellRegistration.ParseAddPaneArg(System.Array.Empty<string>()));
    }
}
