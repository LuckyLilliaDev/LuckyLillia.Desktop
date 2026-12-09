using LuckyLilliaDesktop.Utils;
using Xunit;

namespace LuckyLilliaDesktop.Tests;

public class AppIdentityTests : IDisposable
{
    private readonly string _tempDir;

    public AppIdentityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ll_identity_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        AppIdentity.SetLauncherExePathForTest(string.Empty);
        Environment.SetEnvironmentVariable(AppIdentity.LauncherExeEnvVar, null);
    }

    public void Dispose()
    {
        AppIdentity.SetLauncherExePathForTest(string.Empty);
        Environment.SetEnvironmentVariable(AppIdentity.LauncherExeEnvVar, null);
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("k7m2p9q4a.exe", true)]
    [InlineData("MyApp_01.exe", true)]
    [InlineData("tool-helper.exe", true)]
    [InlineData("LuckyLillia.exe", false)]
    [InlineData("LuckyLilliaDesktop.exe", false)]
    [InlineData("lucky-lillia-desktop.exe", false)]
    [InlineData("llbot.exe", false)]
    [InlineData("my_llbot_app.exe", false)]
    [InlineData("svchost.exe", false)]
    [InlineData("explorer.exe", false)]
    [InlineData("dotnet.exe", false)]
    [InlineData("CON.exe", false)]
    [InlineData("NUL.exe", false)]
    [InlineData("1234abcd.exe", false)]
    [InlineData("ab.exe", false)]
    [InlineData("sub/name.exe", false)]
    [InlineData("noext", false)]
    [InlineData("", false)]
    public void IsValidRandomExeName_ValidatesStrictly(string candidate, bool expected)
    {
        Assert.Equal(expected, AppIdentity.IsValidRandomExeName(candidate));
    }

    [Fact]
    public void ShouldLaunchViaBin_LaunchesRootExeButSkipsDevAndBinRandomized()
    {
        var rootExe = Path.Combine(_tempDir, "LuckyLillia.exe");
        var distExe = Path.Combine(_tempDir, "lucky-lillia-desktop.exe");
        var customRootExe = Path.Combine(_tempDir, "MyLauncher.exe");
        File.WriteAllText(rootExe, string.Empty);

        Assert.True(AppIdentity.ShouldLaunchViaBin(rootExe));
        Assert.True(AppIdentity.ShouldLaunchViaBin(distExe));
        Assert.True(AppIdentity.ShouldLaunchViaBin(customRootExe));

        // 开发态：同级带 .deps.json 或 dotnet.exe 跳过
        var devExe = Path.Combine(_tempDir, "LuckyLilliaDesktop.exe");
        File.WriteAllText(devExe, string.Empty);
        File.WriteAllText(Path.Combine(_tempDir, "LuckyLilliaDesktop.deps.json"), "{}");
        Assert.False(AppIdentity.ShouldLaunchViaBin(devExe));
        Assert.False(AppIdentity.ShouldLaunchViaBin(Path.Combine(_tempDir, "dotnet.exe")));

        // 已经在 <root>\bin\<random>.exe 中运行时不再跳板
        var binDir = Path.Combine(_tempDir, "bin");
        Directory.CreateDirectory(Path.Combine(binDir, "llbot"));
        var binRandExe = Path.Combine(binDir, "k7m2p9q4a.exe");
        Assert.True(AppIdentity.IsBinRandomizedExecutablePath(binRandExe));
        Assert.False(AppIdentity.ShouldLaunchViaBin(binRandExe));
    }

    [Fact]
    public void ResolveAppRootDirectory_ReturnsParentOnlyWhenBinBelongsToAppRoot()
    {
        // 普通名为 bin 的空目录（无 llbot 子目录、上级无 app_settings.json）不误回退到上级
        var isolatedBin = Path.Combine(_tempDir, "isolated", "bin");
        Directory.CreateDirectory(isolatedBin);
        Assert.Equal(isolatedBin, AppIdentity.ResolveAppRootDirectory(isolatedBin));

        // 存在 bin\llbot 时识别上级为 appRoot
        var appRoot = Path.Combine(_tempDir, "mybot");
        var appBin = Path.Combine(appRoot, "bin");
        Directory.CreateDirectory(Path.Combine(appBin, "llbot"));
        Assert.Equal(appRoot, AppIdentity.ResolveAppRootDirectory(appBin));
        Assert.Equal(appRoot, AppIdentity.ResolveAppRootDirectory(appBin + Path.DirectorySeparatorChar));

        // 即使根目录本身叫 bin（D:\bin\ -> D:\bin\bin\llbot），依然准确回退到 D:\bin
        var rootNamedBin = Path.Combine(_tempDir, "bin");
        var nestedBin = Path.Combine(rootNamedBin, "bin");
        Directory.CreateDirectory(Path.Combine(nestedBin, "llbot"));
        Assert.Equal(rootNamedBin, AppIdentity.ResolveAppRootDirectory(nestedBin));
    }

    [Fact]
    public void CleanupStaleBinExecutables_RemovesOnlyRandomExesAtBinTopLevel()
    {
        var binDir = Path.Combine(_tempDir, "bin");
        var llbotDir = Path.Combine(binDir, "llbot");
        Directory.CreateDirectory(llbotDir);

        var staleRand = Path.Combine(binDir, "k7m2p9q4a.exe");
        var keepNonRandom = Path.Combine(binDir, "LuckyLillia.exe");
        var keepNode = Path.Combine(llbotDir, "node.exe");
        File.WriteAllText(staleRand, string.Empty);
        File.WriteAllText(keepNonRandom, string.Empty);
        File.WriteAllText(keepNode, string.Empty);

        AppIdentity.CleanupStaleBinExecutables(binDir);

        Assert.False(File.Exists(staleRand));
        Assert.True(File.Exists(keepNonRandom));
        Assert.True(File.Exists(keepNode));
    }

    [Fact]
    public void GenerateRandomExeName_ProducesValidDistinctNamesAvoidingCollisions()
    {
        var existing = "k7m2p9q4a.exe";
        File.WriteAllText(Path.Combine(_tempDir, existing), string.Empty);

        var generated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 50; i++)
        {
            var name = AppIdentity.GenerateRandomExeName(_tempDir, existing);
            Assert.True(AppIdentity.IsValidRandomExeName(name), $"生成的名字未通过校验: {name}");
            Assert.NotEqual(existing, name, StringComparer.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(_tempDir, name)));
            generated.Add(name);
        }

        Assert.True(generated.Count >= 45);
    }

    [Fact]
    public void TryMaterializeExecutable_CreatesWorkingHardlinkOrCopyOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        var src = Path.Combine(_tempDir, "LuckyLillia.exe");
        var dst = Path.Combine(_tempDir, "k7m2p9q4a.exe");
        File.WriteAllText(src, "payload-content");

        Assert.True(AppIdentity.TryMaterializeExecutable(src, dst));
        Assert.True(File.Exists(dst));
        Assert.Equal("payload-content", File.ReadAllText(dst));
    }

    [Fact]
    public void WebViewHostClassName_IsAlwaysRandomizedWithoutBrandKeyword()
    {
        var className = AppIdentity.GetWebViewHostClassName();
        Assert.StartsWith("HostView_", className, StringComparison.Ordinal);
        Assert.DoesNotContain("LuckyLillia", className, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("llbot", className, StringComparison.OrdinalIgnoreCase);
    }
}
