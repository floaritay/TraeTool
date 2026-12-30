using System.Text;
using System.IO;
using TraeTool.Services;
using Xunit;

namespace TraeTool.Tests;

public class UpdateServiceTests
{
    [Theory]
    [InlineData("1.0.1", "1.0.0", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("0.9.9", "1.0.0", false)]
    [InlineData("2.0", "1.9.9", true)]
    [InlineData("v1.2.0", "1.1.0", true)]
    [InlineData("  1.2.3  ", "1.2.2", true)]
    public void IsNewerVersion_compares_parsed_versions(string candidate, string current, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsNewerVersion(candidate, Version.Parse(current)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("not-a-version")]
    [InlineData("1.0.0-beta")]
    public void IsNewerVersion_returns_false_for_unparsable_candidate(string candidate)
    {
        Assert.False(UpdateService.IsNewerVersion(candidate, new Version(1, 0, 0)));
    }

    [Fact]
    public void Sha256Hex_matches_known_digest()
    {
        // echo -n "abc" | sha256sum
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            UpdateService.Sha256Hex(Encoding.ASCII.GetBytes("abc")));
    }

    [Fact]
    public void Sha256Hex_of_empty_input()
    {
        Assert.Equal(
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            UpdateService.Sha256Hex(Array.Empty<byte>()));
    }

    [Fact]
    public void NormalizeHash_strips_prefix_and_takes_first_token()
    {
        var hex = new string('a', 64);

        Assert.Equal(hex, UpdateService.NormalizeHash("sha256:" + hex));
        Assert.Equal(hex, UpdateService.NormalizeHash(hex + "  TraeTool-1.0.0.zip"));
        Assert.Equal(hex, UpdateService.NormalizeHash(hex.ToUpperInvariant()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]                 // 长度不足
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")] // 非十六进制
    public void NormalizeHash_rejects_invalid_input(string? raw)
    {
        Assert.Null(UpdateService.NormalizeHash(raw));
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tt_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void IsSingleFilePackage_true_for_staging_with_only_exe()
    {
        var dir = NewTempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "TraeTool.exe"), "x");
            Assert.True(UpdateService.IsSingleFilePackage(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void IsSingleFilePackage_false_when_root_has_dll()
    {
        var dir = NewTempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "TraeTool.exe"), "x");
            File.WriteAllText(Path.Combine(dir, "TraeTool.Core.dll"), "x");
            Assert.False(UpdateService.IsSingleFilePackage(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void IsSingleFilePackage_false_when_runtimes_dir_present()
    {
        var dir = NewTempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "TraeTool.exe"), "x");
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", "win-x64", "native"));
            Assert.False(UpdateService.IsSingleFilePackage(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void IsSingleFilePackage_false_without_exe()
    {
        var dir = NewTempDir();
        try
        {
            Assert.False(UpdateService.IsSingleFilePackage(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void BuildApplyScript_single_file_cleans_stale_program_files()
    {
        var script = UpdateService.BuildApplyScript(
            pid: 4321, exePath: @"C:\apps\TraeTool.exe",
            stagingDir: @"C:\temp\stage", appDir: @"C:\apps", cleanStale: true);

        // 覆盖后清理旧目录模式残留：dll 与 runtimes
        Assert.Contains(@"del /q ""%APP%\*.dll""", script);
        Assert.Contains(@"rmdir /s /q ""%APP%\runtimes""", script);
        // 覆盖与重启仍具备
        Assert.Contains(@"xcopy /s /e /y ""%STG%\*"" ""%APP%\""", script);
        Assert.Contains(@"start """" ""C:\apps\TraeTool.exe""", script);
        // 纯 ASCII
        Assert.All(script, c => Assert.True(c < 128));
    }

    [Fact]
    public void BuildApplyScript_directory_package_keeps_existing_files()
    {
        var script = UpdateService.BuildApplyScript(
            pid: 4321, exePath: @"C:\apps\TraeTool.exe",
            stagingDir: @"C:\temp\stage", appDir: @"C:\apps", cleanStale: false);

        // 目录模式不得删除旧 dll（新包依赖它们）
        Assert.DoesNotContain(@"del /q ""%APP%\*.dll""", script);
        Assert.DoesNotContain("rmdir", script);
        Assert.Contains(@"xcopy /s /e /y ""%STG%\*"" ""%APP%\""", script);
        Assert.Contains(@"start """" ""C:\apps\TraeTool.exe""", script);
    }

    [Fact]
    public void SelectPackage_prefers_singlefile_even_when_directory_listed_first()
    {
        var zips = new (string Name, string Url, string? Digest)[]
        {
            ("TraeTool-1.1.1.zip", "u-dir", "d1"),
            ("TraeTool-1.1.1-singlefile.zip", "u-sf", "d2"),
        };
        var chosen = UpdateService.SelectPackage(zips, new Dictionary<string, string>());
        Assert.Equal("TraeTool-1.1.1-singlefile.zip", chosen.Name);
        Assert.Equal("u-sf", chosen.Url);
        Assert.Equal("d2", chosen.Digest);
    }

    [Fact]
    public void SelectPackage_falls_back_to_directory_when_singlefile_has_no_checksum()
    {
        var zips = new (string Name, string Url, string? Digest)[]
        {
            ("TraeTool-1.1.1.zip", "u-dir", "d1"),
            ("TraeTool-1.1.1-singlefile.zip", "u-sf", null), // 无 digest、也无 .sha256 资产
        };
        var chosen = UpdateService.SelectPackage(zips, new Dictionary<string, string>());
        Assert.Equal("TraeTool-1.1.1.zip", chosen.Name);
    }

    [Fact]
    public void SelectPackage_prefers_singlefile_that_has_sha256_asset()
    {
        var zips = new (string Name, string Url, string? Digest)[]
        {
            ("TraeTool-1.1.1.zip", "u-dir", null),
            ("TraeTool-1.1.1-singlefile.zip", "u-sf", null),
        };
        var shaAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["TraeTool-1.1.1-singlefile.zip"] = "https://x/tt-sf.sha256",
        };
        var chosen = UpdateService.SelectPackage(zips, shaAssets);
        Assert.Equal("TraeTool-1.1.1-singlefile.zip", chosen.Name);
        Assert.Equal("u-sf", chosen.Url);
    }

    [Fact]
    public void SelectPackage_singlefile_suffix_is_case_insensitive()
    {
        var zips = new (string Name, string Url, string? Digest)[]
        {
            ("TraeTool-1.1.1.zip", "u-dir", "d1"),
            ("TraeTool-1.1.1-SingleFile.ZIP", "u-sf", "d2"),
        };
        var chosen = UpdateService.SelectPackage(zips, new Dictionary<string, string>());
        Assert.Equal("u-sf", chosen.Url);
    }

    [Fact]
    public void SelectPackage_only_directory_returns_it()
    {
        var zips = new (string Name, string Url, string? Digest)[]
        {
            ("TraeTool-1.1.1.zip", "u-dir", "d1"),
        };
        var chosen = UpdateService.SelectPackage(zips, new Dictionary<string, string>());
        Assert.Equal("u-dir", chosen.Url);
        Assert.Equal("d1", chosen.Digest);
    }
}
