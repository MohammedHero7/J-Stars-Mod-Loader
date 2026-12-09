using System;
using System.IO;
using System.Windows;
using JStarsModLoader.Core;

namespace JStarsModLoader;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        string rootDir = ResolveRootDirectory();

        bool reapplyRuntime = false;
        string? updatedVersion = null;
        bool isGuiFlagOnly = e.Args.Length > 0;
        for (int i = 0; i < e.Args.Length; i++)
        {
            string arg = e.Args[i];
            if (arg.Equals("--reapply-runtime", StringComparison.OrdinalIgnoreCase))
            {
                reapplyRuntime = true;
            }
            else if (arg.Equals("--updated", StringComparison.OrdinalIgnoreCase))
            {
                updatedVersion = (i + 1 < e.Args.Length && !e.Args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    ? e.Args[++i]
                    : AppUpdater.AppVersion;
            }
            else
            {
                isGuiFlagOnly = false;
                break;
            }
        }

        if (e.Args.Length > 0 && !isGuiFlagOnly && e.Args[0].StartsWith("--", StringComparison.Ordinal))
        {
            int code = CliRunner.Run(e.Args, rootDir);
            Shutdown(code);
            return;
        }

        base.OnStartup(e);
        var window = new MainWindow(rootDir, reapplyRuntime, updatedVersion);
        MainWindow = window;
        window.Show();
    }

    private static string ResolveRootDirectory()
    {
        string baseDir = AppContext.BaseDirectory;
        // If running from src/bin/Release/net8.0-windows/, walk up to the ModLoader root if config/mods exist there
        var di = new DirectoryInfo(baseDir);
        if (di.Parent?.Parent?.Parent?.Name.Equals("src", StringComparison.OrdinalIgnoreCase) == true &&
            di.Parent.Parent.Parent.Parent != null)
        {
            return di.Parent.Parent.Parent.Parent.FullName;
        }
        return baseDir;
    }
}
