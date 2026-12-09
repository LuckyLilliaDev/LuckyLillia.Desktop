using Avalonia;
using System;
using System.Text;
using System.Linq;
using System.Threading;
using LuckyLilliaDesktop.Utils;

namespace LuckyLilliaDesktop;

class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            // Windows 下根目录源文件始终是固定入口: 每次启动在 bin/ 下通过硬链接(回退复制)
            // 生成全新随机 .exe 并拉起它, 根目录入口立即退出; 任何失败都按原进程继续, 不阻断启动。
            MaybeLaunchRandomizedFromBin(args);

            args = ApplyStartupDelay(args);

            // Windows AppCompat 可能给本 exe 打上 __COMPAT_LAYER (如 DetectorsAppHealth),
            // 该变量会被子进程继承。QQ 一旦继承, apphelp 的 GetProcAddress 挂钩
            // (SE_GetProcAddressForCaller) 会在 PMHQ 手动注入的 pmhq.dll (未在 PEB 登记,
            // 无模块名) 调用 GetProcAddress 时对 NULL 模块名执行 _wcsicmp, 读空指针 ->
            // QQ 崩溃 (0xC0000005)。启动即清除, 让 PMHQ/QQ/LLBot 继承干净的环境。
            Environment.SetEnvironmentVariable("__COMPAT_LAYER", null);

            // 开机自启时工作目录为 System32，需要切换到 exe 所在目录
            var exeDir = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(exeDir))
            {
                // macOS .app bundle 特殊处理
                if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX))
                {
                    // 检查是否在 .app bundle 中运行
                    if (exeDir.Contains(".app/Contents/MacOS"))
                    {
                        // 从 /path/to/App.app/Contents/MacOS 提取 .app 所在目录
                        var appBundlePath = exeDir.Substring(0, exeDir.IndexOf(".app/Contents/MacOS"));
                        var parentDir = System.IO.Path.GetDirectoryName(appBundlePath);

                        switch (string.IsNullOrEmpty(parentDir))
                        {
                            // 如果在 /Applications 目录，使用标准的 Application Support 目录
                            case false when parentDir == "/Applications":
                            {
                                var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                                var appSupportDir = System.IO.Path.Combine(homeDir, "Library", "Application Support", "LuckyLilliaDesktop");

                                // 确保目录存在
                                if (!System.IO.Directory.Exists(appSupportDir))
                                {
                                    System.IO.Directory.CreateDirectory(appSupportDir);
                                }

                                Environment.CurrentDirectory = appSupportDir;
                                break;
                            }
                            case false when parentDir.Contains("/AppTranslocation/"):
                            {
                                // macOS App Translocation：尝试获取原始路径，去除隔离标记后重启
                                var translocatedAppPath = exeDir.Substring(0, exeDir.IndexOf(".app/Contents/MacOS")) + ".app";
                                var originalAppPath = Utils.AppTranslocationHelper.GetOriginalPath(translocatedAppPath);

                                if (!string.IsNullOrEmpty(originalAppPath) && originalAppPath != translocatedAppPath)
                                {
                                    // 去除隔离标记
                                    var xattr = new System.Diagnostics.Process();
                                    xattr.StartInfo.FileName = "/usr/bin/xattr";
                                    xattr.StartInfo.Arguments = $"-cr \"{originalAppPath}\"";
                                    xattr.StartInfo.UseShellExecute = false;
                                    xattr.StartInfo.CreateNoWindow = true;
                                    xattr.Start();
                                    xattr.WaitForExit();

                                    // 从原始路径重新启动
                                    System.Diagnostics.Process.Start("/usr/bin/open", $"\"{originalAppPath}\"");
                                    Environment.Exit(0);
                                    return;
                                }

                                // 获取原始路径失败时，回退到 Application Support
                                var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                                var appSupportDir = System.IO.Path.Combine(homeDir, "Library", "Application Support", "LuckyLilliaDesktop");
                                if (!System.IO.Directory.Exists(appSupportDir))
                                    System.IO.Directory.CreateDirectory(appSupportDir);
                                Environment.CurrentDirectory = appSupportDir;
                                break;
                            }
                            case false when System.IO.Directory.Exists(parentDir):
                                // 其他位置：使用 .app 的父目录（自定义工作区）
                                Environment.CurrentDirectory = parentDir;
                                break;
                            default:
                                // 后备方案
                                Environment.CurrentDirectory = exeDir;
                                break;
                        }
                    }
                    else
                    {
                        // 开发环境：使用 exe 所在目录
                        Environment.CurrentDirectory = exeDir;
                    }
                }
                else
                {
                    // 若当前是从 <root>\bin\<random>.exe 启动，工作目录仍回落到 <root>
                    Environment.CurrentDirectory = AppIdentity.ResolveAppRootDirectory(exeDir);
                }
            }

            // 工作目录已定, 现在才能读 app_settings.json 里的 dev 与自定义身份
            DevMode.Initialize();
            AppIdentity.Initialize();

            try
            {
                Console.OutputEncoding = Encoding.UTF8;
                Console.InputEncoding = Encoding.UTF8;
            }
            catch
            {
                // ignored
            }

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            System.IO.File.WriteAllText("crash.log", $"{DateTime.Now}: {ex}");
            throw;
        }
    }

    /// <summary>
    /// Windows 下以根目录源文件为固定入口：每次启动在 bin/ 下生成一份全新随机 .exe（优先 NTFS 硬链接，
    /// 0 额外体积、毫秒级，失败回退复制），清理上次遗留且未占用的旧随机 exe，传入 LL_LAUNCHER_EXE 后
    /// 拉起新进程并退出当前入口进程。已在 bin/&lt;random&gt;.exe 中或处于开发态时直接返回。
    /// </summary>
    private static void MaybeLaunchRandomizedFromBin(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return;

        string exePath, rootDir, curName;
        try
        {
            exePath = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrEmpty(exePath)) return;
            rootDir = System.IO.Path.GetDirectoryName(exePath) ?? string.Empty;
            curName = System.IO.Path.GetFileName(exePath);
            if (string.IsNullOrEmpty(rootDir)) return;
        }
        catch
        {
            return;
        }

        if (!AppIdentity.ShouldLaunchViaBin(exePath)) return;

        var binDir = System.IO.Path.Combine(rootDir, "bin");
        try
        {
            // 同时确保 bin\llbot 存在，使 bin\<random>.exe 后续无需依赖环境变量也能可靠识别 <root>
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(binDir, "llbot"));
        }
        catch
        {
            return;
        }

        AppIdentity.CleanupStaleBinExecutables(binDir);

        var targetName = AppIdentity.GenerateRandomExeName(binDir, curName);
        var targetPath = System.IO.Path.Combine(binDir, targetName);
        if (!AppIdentity.TryMaterializeExecutable(exePath, targetPath))
        {
            // 无写权限 (如装在 Program Files 且非管理员) 等: 不跳板, 原进程继续。
            return;
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = targetPath,
                UseShellExecute = false,
                WorkingDirectory = rootDir,
            };
            psi.Environment[AppIdentity.LauncherExeEnvVar] = exePath;
            foreach (var a in args) psi.ArgumentList.Add(a);

            System.Diagnostics.Process.Start(psi);
            Environment.Exit(0);
        }
        catch
        {
            // 拉起失败: 删掉刚建的副本，按原进程正常启动, 不阻断。
            try { System.IO.File.Delete(targetPath); } catch { }
        }
    }

    private static string[] ApplyStartupDelay(string[] args)
    {
        if (!OperatingSystem.IsWindows() ||
            !args.Contains(StartupManager.StartupDelayArgument, StringComparer.Ordinal))
        {
            return args;
        }

        Thread.Sleep(TimeSpan.FromSeconds(5));
        return args
            .Where(argument => !string.Equals(
                argument,
                StartupManager.StartupDelayArgument,
                StringComparison.Ordinal))
            .ToArray();
    }

    private static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                // 优先使用硬件渲染，软件渲染作为兜底；软件渲染在拖动/动画/阴影场景下帧率很低。
                RenderingMode = RenderingPerformanceHelper.UseReducedMotion
                    ? [Win32RenderingMode.Software]
                    : [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software]
            })
            .WithInterFont()
            .LogToTrace();
}
