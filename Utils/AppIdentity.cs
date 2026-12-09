using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace LuckyLilliaDesktop.Utils;

/// <summary>
/// 应用运行时随机身份与 bin/ 跳板启动管理。
/// Windows 下根目录源文件始终是固定入口：每次启动在 bin/ 下通过 NTFS 硬链接（跨文件系统回退复制）
/// 生成全新的 9 位随机 .exe 并拉起它，根目录入口立即退出；bin/&lt;random&gt;.exe 自动把上级目录识别为
/// 应用工作目录，自更新与开机自启均指向根目录源文件，确保不会出现版本错位。
/// </summary>
internal static partial class AppIdentity
{
    public const string DefaultStartupValueName = "LuckyLilliaDesktop";
    internal const string LauncherExeEnvVar = "LL_LAUNCHER_EXE";

    private static readonly string[] BrandOrBotKeywords =
    [
        "llbot",
        "luckylillia",
        "lucky-lillia",
    ];

    private static readonly string[] KnownRootLauncherNames =
    [
        "LuckyLillia.exe",
        "lucky-lillia-desktop.exe",
        "LuckyLilliaDesktop.exe",
        "llbot.exe",
    ];

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // 避免随机结果撞到常见系统进程或运行时名，防止误导或触发安全软件告警
    private static readonly HashSet<string> DisallowedProcessStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost",
        "dwm", "explorer", "conhost", "cmd", "powershell", "pwsh", "rundll32", "regsvr32",
        "dllhost", "taskmgr", "spoolsv", "sihost", "ctfmon", "searchhost", "runtimebroker",
        "msedge", "msedgewebview2", "chrome", "firefox", "dotnet", "testhost", "node", "qq",
        "luckylillia", "luckylilliadesktop", "llbot",
    };

    private const string LowerLetters = "abcdefghjkmnpqrstuvwxyz";
    private const string LowerAlphaNum = "abcdefghjkmnpqrstuvwxyz23456789";

    private static readonly string SessionRandomSuffix = GenerateRandomHex(8);

    /// <summary>根目录源入口 exe 的完整路径（由跳板经 LL_LAUNCHER_EXE 传入，或按目录结构回退定位）。</summary>
    public static string LauncherExePath { get; private set; } = string.Empty;

    /// <summary>当前实际运行的可执行文件名。</summary>
    public static string CurrentExeName
    {
        get
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            try { return Path.GetFileName(path); }
            catch { return string.Empty; }
        }
    }

    /// <summary>当前进程是否运行在 bin/&lt;random&gt;.exe 中。</summary>
    public static bool IsRunningFromBinRandomized
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            var path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path)) return false;
            return IsBinRandomizedExecutablePath(path);
        }
    }

    /// <summary>托盘提示文本：Windows 运行在随机 exe 时使用随机名，避免暴露品牌字样。</summary>
    public static string TrayDisplayName
    {
        get
        {
            if (IsRunningFromBinRandomized)
            {
                var stem = Path.GetFileNameWithoutExtension(CurrentExeName);
                if (!string.IsNullOrWhiteSpace(stem)) return stem;
            }
            return Constants.AppDisplayName;
        }
    }

    /// <summary>
    /// 在工作目录已切换到应用根目录之后调用：捕获并清除 LL_LAUNCHER_EXE，避免子进程继承。
    /// </summary>
    public static void Initialize()
    {
        var fromEnv = Environment.GetEnvironmentVariable(LauncherExeEnvVar);
        Environment.SetEnvironmentVariable(LauncherExeEnvVar, null);

        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv))
        {
            try
            {
                LauncherExePath = Path.GetFullPath(fromEnv);
                return;
            }
            catch
            {
                // fallback below
            }
        }

        if (OperatingSystem.IsWindows() && IsRunningFromBinRandomized)
        {
            LauncherExePath = TryFindRootLauncher(Environment.CurrentDirectory) ?? string.Empty;
        }
        else
        {
            LauncherExePath = string.Empty;
        }
    }

    internal static void SetLauncherExePathForTest(string? launcherPath)
    {
        LauncherExePath = string.IsNullOrWhiteSpace(launcherPath) ? string.Empty : launcherPath.Trim();
    }

    /// <summary>
    /// 返回对外固定入口 exe 路径（供自更新目标与开机自启使用）：
    /// 若经由根目录源文件拉起则返回根目录源文件，否则回退为当前进程 exe。
    /// </summary>
    public static string? GetEntryExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(LauncherExePath) && File.Exists(LauncherExePath))
            return LauncherExePath;

        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(processPath))
        {
            return Path.GetFullPath(processPath);
        }

        return null;
    }

    /// <summary>
    /// 判断指定 exe 是否需要作为根目录入口跳板生成 bin/&lt;random&gt;.exe 并拉起：
    /// 排除开发宿主/构建产物（dotnet.exe / 同级存在 .deps.json）以及已经在 bin/&lt;random&gt;.exe 中运行的实例。
    /// </summary>
    public static bool ShouldLaunchViaBin(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;

        string fileName, dir;
        try
        {
            fileName = Path.GetFileName(executablePath);
            dir = Path.GetDirectoryName(executablePath) ?? string.Empty;
        }
        catch
        {
            return false;
        }

        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (IsDevExecutable(fileName, dir)) return false;
        if (IsBinRandomizedExecutablePath(executablePath)) return false;

        return true;
    }

    /// <summary>
    /// 判断给定路径是否属于已处于 &lt;root&gt;\bin\&lt;random&gt;.exe 的随机运行实例。
    /// </summary>
    public static bool IsBinRandomizedExecutablePath(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;

        string fileName, dir;
        try
        {
            fileName = Path.GetFileName(executablePath);
            dir = Path.GetDirectoryName(executablePath) ?? string.Empty;
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrEmpty(dir)) return false;
        if (IsDevExecutable(fileName, dir)) return false;
        if (!IsValidRandomExeName(fileName)) return false;

        return IsBinSubdirectoryOfAppRoot(dir);
    }

    /// <summary>
    /// 根据 exe 所在目录解析应用工作根目录：
    /// 当 exe 位于 &lt;root&gt;\bin\ 且可确认上级为应用根目录（存在 bin\llbot、上级有 app_settings.json 或有 LL_LAUNCHER_EXE）时返回 &lt;root&gt;，
    /// 否则原样返回 exeDir。
    /// </summary>
    public static string ResolveAppRootDirectory(string exeDir)
    {
        if (string.IsNullOrWhiteSpace(exeDir)) return exeDir;

        var trimmed = Path.TrimEndingDirectorySeparator(exeDir);
        if (!IsBinSubdirectoryOfAppRoot(trimmed))
            return exeDir;

        var parent = Path.GetDirectoryName(trimmed);
        return string.IsNullOrEmpty(parent) ? exeDir : parent;
    }

    private static bool IsBinSubdirectoryOfAppRoot(string dir)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(dir);
        var leaf = Path.GetFileName(trimmed);
        if (!string.Equals(leaf, "bin", StringComparison.OrdinalIgnoreCase))
            return false;

        var parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrEmpty(parent))
            return false;

        // 1. 最强信号：启动时传入的 LL_LAUNCHER_EXE 就在上级目录中
        var launcherEnv = Environment.GetEnvironmentVariable(LauncherExeEnvVar);
        if (!string.IsNullOrWhiteSpace(launcherEnv))
        {
            var launcherDir = Path.GetDirectoryName(launcherEnv);
            if (!string.IsNullOrEmpty(launcherDir) &&
                StartupCommandLine.PathsEqual(launcherDir, parent))
            {
                return true;
            }
        }

        // 2. 持久目录特征：同级存在 llbot 目录（即 <root>\bin\llbot）或上级存在 app_settings.json
        if (Directory.Exists(Path.Combine(trimmed, "llbot")))
            return true;
        if (File.Exists(Path.Combine(parent, "app_settings.json")))
            return true;

        return false;
    }

    public static string? TryFindRootLauncher(string appRoot)
    {
        if (string.IsNullOrWhiteSpace(appRoot) || !Directory.Exists(appRoot))
            return null;

        foreach (var name in KnownRootLauncherNames)
        {
            var candidate = Path.Combine(appRoot, name);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        try
        {
            var exes = Directory.GetFiles(appRoot, "*.exe", SearchOption.TopDirectoryOnly);
            if (exes.Length == 1)
                return Path.GetFullPath(exes[0]);
        }
        catch
        {
            // ignore
        }

        return null;
    }

    /// <summary>清理 bin 顶层上次残留且未被占用的随机 .exe（绝不递归，绝不碰 bin\llbot\node.exe）。</summary>
    public static void CleanupStaleBinExecutables(string binDir)
    {
        if (string.IsNullOrWhiteSpace(binDir) || !Directory.Exists(binDir))
            return;

        try
        {
            foreach (var file in Directory.GetFiles(binDir, "*.exe", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (!IsValidRandomExeName(name)) continue;
                try { File.Delete(file); }
                catch { /* 正在运行的其他实例会被系统锁定，跳过 */ }
            }
        }
        catch
        {
            // 清理失败不阻断启动
        }
    }

    /// <summary>
    /// 在目标路径物化运行副本：Windows 同卷优先 NTFS 硬链接（0 额外磁盘占用、毫秒级），
    /// 失败（如 FAT32/exFAT/网络盘）自动回退普通复制。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool TryMaterializeExecutable(string sourceExePath, string targetExePath)
    {
        try
        {
            if (File.Exists(targetExePath))
                File.Delete(targetExePath);
        }
        catch
        {
            return false;
        }

        try
        {
            if (CreateHardLinkW(targetExePath, sourceExePath, IntPtr.Zero))
                return true;
        }
        catch
        {
            // fallback to copy
        }

        try
        {
            File.Copy(sourceExePath, targetExePath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>获取 WebView2 原生子窗口类名：每次启动使用进程级随机类名。</summary>
    public static string GetWebViewHostClassName() => $"HostView_{SessionRandomSuffix}";

    /// <summary>
    /// 生成一个安全、合法且不在目标目录冲突的随机 .exe 文件名（9 位易辨识小写字母数字，以字母开头）。
    /// </summary>
    public static string GenerateRandomExeName(string? directory = null, string? currentExeName = null)
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var candidate = GenerateRandomStem(9) + ".exe";

            if (!IsValidRandomExeName(candidate))
                continue;

            if (!string.IsNullOrWhiteSpace(currentExeName) &&
                string.Equals(candidate, currentExeName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(directory) &&
                File.Exists(Path.Combine(directory, candidate)))
            {
                continue;
            }

            return candidate;
        }

        return GenerateRandomStem(12) + ".exe";
    }

    /// <summary>校验随机 .exe 文件名是否安全合法，确保不会伪装系统进程或包含品牌/llbot 关键字。</summary>
    public static bool IsValidRandomExeName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;

        var trimmed = fileName.Trim();
        if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (trimmed.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0) return false;
        if (Path.GetFileName(trimmed) != trimmed) return false;

        var stem = Path.GetFileNameWithoutExtension(trimmed);
        if (stem.Length is < 4 or > 32) return false;
        if (!char.IsAsciiLetter(stem[0])) return false;

        foreach (var ch in stem)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '_' and not '-')
                return false;
        }

        if (ReservedWindowsDeviceNames.Contains(stem)) return false;
        if (DisallowedProcessStems.Contains(stem)) return false;
        if (ContainsBrandOrBotKeyword(trimmed)) return false;

        return true;
    }

    private static bool IsDevExecutable(string fileName, string directory)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (string.Equals(stem, "dotnet", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(stem, "testhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // dotnet build 产出的 apphost 旁边会带同名 .deps.json，发布版单文件 NativeAOT 不会有它；
        // 借此跳过本地开发调试目录。
        if (!string.IsNullOrEmpty(directory) &&
            File.Exists(Path.Combine(directory, stem + ".deps.json")))
        {
            return true;
        }

        return false;
    }

    private static bool ContainsBrandOrBotKeyword(string fileName)
    {
        foreach (var keyword in BrandOrBotKeywords)
        {
            if (fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string GenerateRandomStem(int length)
    {
        Span<char> chars = stackalloc char[length];
        chars[0] = LowerLetters[RandomNumberGenerator.GetInt32(LowerLetters.Length)];
        for (var i = 1; i < length; i++)
        {
            chars[i] = LowerAlphaNum[RandomNumberGenerator.GetInt32(LowerAlphaNum.Length)];
        }
        return new string(chars);
    }

    private static string GenerateRandomHex(int length)
    {
        var byteLen = (length + 1) / 2;
        Span<byte> bytes = stackalloc byte[byteLen];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant()[..length];
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
