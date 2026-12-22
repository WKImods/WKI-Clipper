using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>What installer.iss must keep in step by hand. Reads the script; nothing is compiled or installed.</summary>
public sealed class InstallerScriptTests
{
    [Fact]
    public void Moving_an_installation_deletes_every_ffmpeg_file_setup_put_there()
    {
        var script = File.ReadAllText(FindScript());
        var installed = Regex.Matches(script, @"^Source: ""[^""]*\\Assets\\ffmpeg\\([^""\\*]+)""", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToList();
        var removal = Regex.Match(script, @"procedure RemoveOldProgramFiles\(\);.*?^end;",
            RegexOptions.Singleline | RegexOptions.Multiline);

        Assert.Contains("ffmpeg.exe", installed);
        Assert.True(removal.Success, "RemoveOldProgramFiles not found");
        // A file left behind keeps its folder, and with it the whole old installation folder.
        Assert.All(installed, name => Assert.Contains($@"DeleteFile(D + 'Assets\ffmpeg\{name}');", removal.Value));
    }

    private static string FindScript()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "installer.iss");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("installer.iss not found above " + AppContext.BaseDirectory);
    }
}
