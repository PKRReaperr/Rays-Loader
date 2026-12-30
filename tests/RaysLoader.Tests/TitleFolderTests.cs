using System.Diagnostics;
using System.Text.RegularExpressions;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.Tests;

/// <summary>The folder that is named after an untrusted title, and the options that make yt-dlp use it.</summary>
public sealed class TitleFolderTests : IDisposable
{
    private const string FieldFolder = "%(rays_folder|Untitled)s/";
    private const string FileTemplate = "%(title).200B [%(id)s].%(ext)s";
    private readonly string _root = Directory.CreateTempSubdirectory("RaysLoaderTitles").FullName;
    private readonly YtDlpArgumentBuilder _builder = new();

    public void Dispose()
    {
        // First, because a recursive delete reports an error for a junction without administrator rights.
        foreach (var link in Directory.GetDirectories(_root, "Movies*", SearchOption.AllDirectories).Where(path => new DirectoryInfo(path).LinkTarget is not null)) Directory.Delete(link);
        Directory.Delete(_root, recursive: true);
    }

    public static TheoryData<string, string> Titles => new()
    {
        { "Holiday 2024 (part 1)", "Holiday 2024 (part 1)" },
        { "Déjà vu 日本語 🎬", "Déjà vu 日本語 🎬" },
        { "", "Untitled" },
        { " \t ", "Untitled" },
        { ".", "Untitled" },
        { "..", "Untitled" },
        { ". . .", "Untitled" },
        { "\u200b\u202e", "Untitled" },
        { @"..\..\evil", ".._.._evil" },
        { "../../evil", ".._.._evil" },
        { @"C:\Windows", "C__Windows" },
        { @"\\server\share", "__server_share" },
        { "a<b>c:d\"e/f\\g|h?i*j", "a_b_c_d_e_f_g_h_i_j" },
        { "trailing. . ", "trailing" },
        { "two\r\nlines", "two lines" },
        { "abc\u202egpj.exe", "abcgpj.exe" },
        { "CON", "_CON" },
        { "nul.txt", "_nul.txt" },
        { "COM1 .x", "_COM1 .x" },
        { "LPT\u00b9", "_LPT\u00b9" },
        { "conin$", "_conin$" },
        { "Console", "Console" },
        { "%TEMP% $HOME ~", "%TEMP% $HOME ~" },
        { new string('x', 300), new string('x', 80) },
        // It would end with a space after it is shortened.
        { new string('x', 79) + " yz", new string('x', 79) },
        // Half of a surrogate pair is never left.
        { new string('x', 79) + "🎬🎬", new string('x', 79) },
    };

    [Theory]
    [MemberData(nameof(Titles))]
    public void AnyTitleBecomesOneSafeName(string title, string expected)
    {
        var name = TitleFolder.CreateName(title);

        Assert.Equal(expected, name);
        Assert.Equal(_root, Path.GetDirectoryName(Path.GetFullPath(Path.Combine(_root, name))));
        // A title that was made safe already stays the same.
        Assert.Equal(name, TitleFolder.CreateName(name));
    }

    /// <summary>The rules that yt-dlp gets for a title it finds itself lead to the same names.</summary>
    [Theory]
    [MemberData(nameof(Titles))]
    public void TheRulesForYtDlpGiveTheSameName(string title, string expected)
    {
        var name = ReplaceRules(Build(Request())).Aggregate(title, (text, rule) => Regex.Replace(text, rule.Pattern, rule.Replacement));

        // Python counts characters and not halves of them, so only emoji can be shortened less.
        if (title.EndsWith("🎬🎬", StringComparison.Ordinal)) Assert.StartsWith(expected, name, StringComparison.Ordinal);
        else Assert.Equal(expected, name);
    }

    [Fact]
    public void NothingChangesWhileTheOptionIsOff()
    {
        var request = Request() with { SubfolderByTitle = false, SubfolderTitle = "ignored" };

        var arguments = Build(request);

        Assert.Equal(["-P", _root, "-o", FileTemplate, "-f"], arguments.Skip(arguments.IndexOf("-P")).Take(5));
        Assert.Equal(1, arguments.Count(argument => argument == "-o"));
        Assert.DoesNotContain(arguments, argument => argument.Contains("rays_", StringComparison.Ordinal) || argument.Contains("metadata", StringComparison.Ordinal));
        Assert.Null(TitleFolder.NameOf(request));
        var clip = request with { Trim = new TrimRange(true, 10, 30) };
        Assert.Equal(["-P", @"C:\w", "-P", @"temp:C:\w", "-o", YtDlpArgumentBuilder.ClipTemplate(clip.Trim)], ClipOutputPlan.Create(clip, new AppSettings()).BuildArguments(@"C:\w"));
    }

    [Fact]
    public void ALinkThatWasNotAnalyzedUsesThePlaylistOrVideoTitle()
    {
        var arguments = Build(Request());

        Assert.Equal(_root, arguments[arguments.IndexOf("-P") + 1]);
        Assert.Equal(FieldFolder + FileTemplate, Templates(arguments)[0]);
        Assert.StartsWith("chapter:" + FieldFolder, Templates(arguments)[1], StringComparison.Ordinal);
        Assert.Equal(@"%(playlist,title|Untitled)s:(?P<rays_folder>[\s\S]+)", arguments[arguments.IndexOf("--parse-metadata") + 1]);
        // yt-dlp writes these before any rule applies to the title.
        Assert.Equal("pl_video,pl_thumbnail,pl_description,pl_infojson:" + FileTemplate, Templates(arguments)[2]);
        Assert.Equal("https://example.test/watch", arguments[^1]);
    }

    [Fact]
    public void AnAnalyzedPlaylistHasOneFixedFolderForAllItsFiles()
    {
        var arguments = Build(Request() with { SubfolderTitle = @"..\Mix: 100% $HOME ~ 'it'" });

        const string folder = ".._Mix_ 100%(rays_none|%)s %(rays_none|$)sHOME %(rays_none|~)s %(rays_none|')sit%(rays_none|')s/";
        Assert.Equal(folder + FileTemplate, Templates(arguments)[0]);
        Assert.StartsWith("chapter:" + folder, Templates(arguments)[1], StringComparison.Ordinal);
        Assert.Equal(2, Templates(arguments).Length);
        Assert.DoesNotContain("--replace-in-metadata", arguments);
    }

    [Theory]
    [InlineData("-o \"%(id)s.%(ext)s\"", "")]
    [InlineData("", "--output=%(id)s.%(ext)s")]
    public void AnOutputTemplateInTheAdvancedArgumentsReplacesTheFolderToo(string inSettings, string inRequest)
    {
        var settings = new AppSettings { AdditionalArguments = inSettings };
        var request = Request() with { AdditionalArguments = inRequest };

        var arguments = _builder.BuildDownloadArguments(request, settings, null);

        Assert.Equal("%(id)s.%(ext)s", arguments[arguments.ToList().LastIndexOf("--output") + 1]);
        Assert.DoesNotContain(arguments, argument => argument.Contains("rays_folder", StringComparison.Ordinal));
        var clip = ClipOutputPlan.Create(request with { Trim = new TrimRange(true, 10, 30) }, settings);
        Assert.Contains("%(id)s.%(ext)s", clip.BuildArguments(@"C:\w"));
    }

    [Fact]
    public void OtherAdvancedOutputOptionsWorkTogetherWithTheFolder()
    {
        var arguments = Build(Request() with { AdditionalArguments = "-P D:/Other -P subtitle:subs -o \"thumbnail:%(id)s.%(ext)s\" --replace-in-metadata title a b" });

        // The last value of an option wins in yt-dlp, and the folder is inside the one it names.
        Assert.Equal(FieldFolder + FileTemplate, Templates(arguments)[0]);
        Assert.True(arguments.LastIndexOf("--paths") > arguments.IndexOf("-P"));
        Assert.True(arguments.LastIndexOf("--output") > arguments.LastIndexOf("-o"));
        // After the user's own rules, so that the folder follows them and stays safe.
        Assert.True(arguments.IndexOf("--parse-metadata") > arguments.IndexOf("title"));
    }

    [Fact]
    public void AFileNameTemplateWithAFullPathStaysAsItIs() =>
        Assert.Equal([@"D:\Media\%(title)s.%(ext)s"], Templates(Build(Request() with { FilenameTemplate = @"D:\Media\%(title)s.%(ext)s" })));

    [Fact]
    public void TheMetadataRulesComeBeforeTheEndOfTheOptions()
    {
        var arguments = Build(Request() with { AdditionalArguments = "-- https://example.test/second" });

        Assert.True(arguments.LastIndexOf("--replace-in-metadata") < arguments.IndexOf("--"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Movies")]
    public void ALinkInTheOutputFolderIsNeverUsedAsTheTitleFolder(string playlist)
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(_root, "output")).FullName;
        CreateJunction(Path.Combine(output, "Movies"), elsewhere);
        CreateJunction(Path.Combine(output, "Movies_"), elsewhere);
        var request = Request() with { OutputDirectory = output, SubfolderTitle = playlist };

        // Also in the folder that an advanced argument names instead.
        foreach (var arguments in new[] { Build(request), Build(request with { OutputDirectory = @"C:\Media", AdditionalArguments = $"-P \"{output.Replace('\\', '/')}\"" }) })
        {
            if (playlist.Length > 0) Assert.StartsWith("Movies__/", Templates(arguments)[0], StringComparison.Ordinal);
            else Assert.Equal("movies__", ReplaceRules(arguments).Aggregate("movies", (text, rule) => Regex.Replace(text, rule.Pattern, rule.Replacement)), ignoreCase: true);
        }

        using var folder = TitleFolder.Open(output, request with { SubfolderTitle = "Movies" });
        Assert.Equal(Path.Combine(output, "Movies__"), folder.Path);
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    [Fact]
    public void AnOpenFolderCannotBeReplacedAndLeavesNothingBehind()
    {
        File.WriteAllText(Path.Combine(_root, "Taken"), "a file");
        var request = Request() with { SubfolderTitle = "Taken" };

        using (var folder = TitleFolder.Open(_root, request))
        {
            Assert.Equal(Path.Combine(_root, "Taken_"), folder.Path);
            Assert.ThrowsAny<IOException>(() => Directory.Move(folder.Path, folder.Path + "moved"));
        }

        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_root, "Taken_")));
        using var again = TitleFolder.Open(_root, request);
        Assert.Equal(Path.Combine(_root, "Taken_"), again.Path);
    }

    private DownloadRequest Request() => new() { Url = "https://example.test/watch", OutputDirectory = _root, SubfolderByTitle = true };

    private List<string> Build(DownloadRequest request) => [.. _builder.BuildDownloadArguments(request, new AppSettings(), null)];

    private static string[] Templates(List<string> arguments) => arguments.Where((_, index) => index > 0 && arguments[index - 1] == "-o").ToArray();

    private static IEnumerable<(string Pattern, string Replacement)> ReplaceRules(List<string> arguments)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] != "--replace-in-metadata") continue;
            Assert.Equal("rays_folder", arguments[index + 1]);
            yield return (arguments[index + 2], arguments[index + 3]);
        }
    }

    private static void CreateJunction(string link, string target)
    {
        var startInfo = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target }) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
