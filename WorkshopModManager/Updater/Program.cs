using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace WorkshopModManager.Updater
{
    // 独立更新器等待主程序退出。安装版交给安装程序，免安装版通过文件清单替换程序文件。
    internal static class Program
    {
        private const string StageName = ".workshop-mod-update";
        private const string Manifest = "program-files.txt";
        private const string ApplicationFile = "WorkshopModManager.exe";
        private const string SetupFile = "WorkshopModManager-Setup-x64.exe";
        private const string InstanceName = @"Local\WorkshopModManager.01";

        [STAThread]
        private static int Main(string[] args)
        {
            var stage = Path.GetDirectoryName(typeof(Program).Assembly.Location);
            try
            {
                if (args.Length == 2 && args[0] == "installed")
                {
                    WaitForApp(int.Parse(args[1]));
                    RunSetup(stage);
                    File.Delete(Path.Combine(stage, "active"));
                    return 0;
                }
                if (!Path.GetFileName(stage).Equals(StageName, StringComparison.OrdinalIgnoreCase) ||
                    (File.GetAttributes(stage) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("请通过工坊 Mod 管理器启动更新。");
                var program = Path.GetDirectoryName(stage);
                var recover = args.Length == 0 || args[0] == "recover";
                if (!recover && (args.Length != 2 || (args[0] != "portable" && args[0] != "apply-only")))
                    throw new ArgumentException("更新参数无效。");
                if (args.Length == 2)
                    WaitForApp(int.Parse(args[1]));

                // 与主程序共用单实例锁，避免有人在替换程序文件时重新打开应用。
                using (var mutex = new Mutex(false, InstanceName))
                {
                    var owns = false;
                    try
                    {
                        try { owns = mutex.WaitOne(TimeSpan.FromSeconds(20)); }
                        catch (AbandonedMutexException) { owns = true; }
                        if (!owns)
                            throw new InvalidOperationException("请先关闭正在运行的工坊 Mod 管理器。");
                        var applying = Path.Combine(stage, "applying");
                        if (File.Exists(applying))
                            RollBack(program, stage, applying);
                        else if (!recover)
                            Apply(program, stage, applying);
                        try { Clean(stage); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                        File.Delete(Path.Combine(stage, "active"));
                    }
                    finally { if (owns) mutex.ReleaseMutex(); }
                }
                if (args.Length != 2 || args[0] != "apply-only")
                    Process.Start(new ProcessStartInfo(Path.Combine(program, ApplicationFile)) { WorkingDirectory = program });
                return 0;
            }
            catch (Exception error)
            {
                if (File.Exists(Path.Combine(stage, "managed-by-workshop-mod-manager")) &&
                    !File.Exists(Path.Combine(stage, "applying")))
                {
                    try { File.Delete(Path.Combine(stage, "active")); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                var message = "程序更新未完成。\r\n\r\n" + error.Message;
                if (args.Length == 2 && args[0] == "apply-only")
                    File.WriteAllText(Path.Combine(stage, "failure.txt"), message);
                else
                    MessageBox.Show(message, "工坊 Mod 管理器更新", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        private static void WaitForApp(int pid)
        {
            if (pid == 0)
                return;
            Process app;
            try { app = Process.GetProcessById(pid); }
            catch (ArgumentException) { return; }
            using (app)
                if (app.ProcessName.Equals("WorkshopModManager", StringComparison.OrdinalIgnoreCase) &&
                    !app.WaitForExit(60000))
                    throw new InvalidOperationException("请先关闭正在运行的工坊 Mod 管理器。");
        }

        private static void RunSetup(string stage)
        {
            var setup = Path.Combine(stage, SetupFile);
            try
            {
                using (var process = Process.Start(new ProcessStartInfo(setup) { WorkingDirectory = stage }))
                    process.WaitForExit();
            }
            finally { File.Delete(setup); }
        }

        // 先检查旧版与新版的文件清单，发现用户文件与新版程序文件同名时停止更新。
        private static void Apply(string program, string stage, string applying)
        {
            var payload = Path.Combine(stage, "payload");
            var previous = Path.Combine(stage, "previous");
            var fresh = ReadList(Path.Combine(payload, Manifest));
            var old = ReadList(Path.Combine(stage, "old-files.txt"));
            var paths = fresh.Union(old, StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => string.Equals(name, ApplicationFile, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var name in paths)
            {
                var target = CheckedPath(program, name);
                if (Directory.Exists(target) || (File.Exists(target) && !old.Contains(name)))
                    throw new IOException("已有同名文件，已保留该文件。\r\n" + target);
                if (fresh.Contains(name) && !File.Exists(CheckedPath(payload, name)))
                    throw new IOException("更新包缺少程序文件。\r\n" + name);
            }
            Directory.CreateDirectory(previous);
            // 先持久化更新中的标记，再逐个替换文件，旧文件保存在 previous 中供恢复使用。
            using (var marker = new FileStream(applying, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                marker.WriteByte(1);
                marker.Flush(true);
            }
            try
            {
                foreach (var name in paths)
                {
                    var target = CheckedPath(program, name);
                    var backup = CheckedPath(previous, name);
                    if (fresh.Contains(name))
                    {
                        var source = CheckedPath(payload, name);
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        if (File.Exists(target))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(backup));
                            File.Replace(source, target, backup);
                        }
                        else
                            File.Move(source, target);
                    }
                    else if (File.Exists(target))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(backup));
                        File.Move(target, backup);
                    }
                }
                File.Move(applying, Path.Combine(stage, "committed"));
            }
            catch
            {
                RollBack(program, stage, applying, fresh);
                throw;
            }
        }

        // 新文件已从 payload 移走时，先撤回这次写入，再把 previous 中保存的旧文件恢复。
        private static void RollBack(string program, string stage, string applying, HashSet<string> fresh = null)
        {
            var payload = Path.Combine(stage, "payload");
            var previous = Path.Combine(stage, "previous");
            var journalList = Path.Combine(stage, "new-files.txt");
            fresh = fresh ?? ReadList(journalList);
            var old = ReadList(Path.Combine(stage, "old-files.txt"));
            foreach (var name in fresh.Union(old, StringComparer.OrdinalIgnoreCase))
            {
                var target = CheckedPath(program, name);
                var backup = CheckedPath(previous, name);
                var source = CheckedPath(payload, name);
                if (fresh.Contains(name) && !File.Exists(source) && File.Exists(target))
                {
                    if (File.Exists(backup))
                        File.Replace(backup, target, source);
                    else
                        File.Move(target, source);
                }
                else if (File.Exists(backup))
                    File.Move(backup, target);
            }
            File.Delete(applying);
        }

        private static HashSet<string> ReadList(string path)
        {
            return new HashSet<string>(File.ReadAllLines(path), StringComparer.OrdinalIgnoreCase);
        }

        private static string CheckedPath(string root, string relative)
        {
            var path = root;
            foreach (var part in relative.Split('/'))
            {
                if (part.Length == 0 || part.EndsWith(".") || part.EndsWith(" ") ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    part.Equals(StageName, StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(part, @"\A(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|\z)", RegexOptions.IgnoreCase))
                    throw new IOException("更新清单包含无效的程序文件路径。");
                path = Path.Combine(path, part);
                if ((File.Exists(path) || Directory.Exists(path)) &&
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("程序目录包含重定向文件或目录。\r\n" + path);
            }
            return path;
        }

        private static void Clean(string stage)
        {
            foreach (var name in new[] { "payload", "previous" })
            {
                var directory = CheckedPath(stage, name);
                if (Directory.Exists(directory))
                    Directory.Delete(directory, true);
            }
            foreach (var name in new[] { "old-files.txt", "new-files.txt", "committed" })
                File.Delete(Path.Combine(stage, name));
        }
    }
}
