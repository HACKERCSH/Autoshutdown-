// 定时关机 AutoShutdown（C# / .NET Framework 4.x，单个 exe，无需安装运行库）
//
// 多任务版：可添加多个时间段（任务），每个任务各有自己的
//   提醒窗口时间 dialog、系统消息时间 warn、关机时间 shutdown。
// 默认任务（每天）：22:30 提醒窗口 → 22:35 系统消息“还有5分钟关机” → 22:40 立即关闭电脑
// （到关机时间立即关机；桌面会话中不再等待 5 分钟倒计时）。
//
// 组成：
//   AutoShutdown.exe            管理程序：计划窗口（任务列表、添加/编辑/删除/启用任务、key 输入栏）+ 托盘图标
//   AutoShutdown.exe --task     登录任务（登录后 20 秒启动、后台运行 24 小时）：按全部启用任务发送消息并关机
//   AutoShutdown.exe --remove   卸载：退出托盘程序、取消挂起关机、删除登录任务
//   AutoShutdown.exe --key K    快捷管理：pass / pause / 2c0l2a8s1s7d / 2c0s1h017666 / continue
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AutoShutdown
{
    // ------------------------------------------------------------------ 设置 / 路径 / 状态

    internal static class Settings
    {
        public const int DefaultWarnMinute = 22 * 60 + 35;     // 22:35 系统消息
        public const int DefaultShutdownMinute = 22 * 60 + 40; // 22:40 关机
        public const int DefaultDialogMinute = 22 * 60 + 30;   // 22:30 提醒窗口（仅桌面会话）
        public const int GraceSeconds = 0;                     // 到关机时间立即关机（不再等待倒计时）
        public const int PassShutdownMinute = 22 * 60 + 45;    // key pass：延迟到 22:45 关机
        public const int PassWindowStart = 22 * 60 + 30;       // key pass 只对内置常驻任务（22:40 关机）生效
        public const int PassWindowEnd = 22 * 60 + 40;
        public const int ShutdownWindowSeconds = 90;           // 只在关机时间到后这段窗口内触发关机（避免启动时补执行已过点任务）

        public static bool IsAdmin;

        public static string TimeText(int minute)
        {
            minute = ((minute % 1440) + 1440) % 1440;
            return (minute / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (minute % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        /// <summary>解析 "HH:mm" 或分钟数；无效返回 -1。</summary>
        public static int ParseMinute(string text)
        {
            if (text == null) return -1;
            text = text.Trim();
            int n;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n >= 0 && n <= 1439) return n;
            DateTime t;
            if (DateTime.TryParseExact(text, new[] { "HH:mm", "H:mm", "HH.mm", "H.mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
                return t.Hour * 60 + t.Minute;
            return -1;
        }
    }

    internal static class AppInfo
    {
        public static readonly string ExePath = Application.ExecutablePath;
        public static readonly string ExeDir = Path.GetDirectoryName(ExePath);

        // 64 位系统上 32 位进程重定向后仍是 C:\ProgramData；32 位系统上为 C:\Program Files (x86)\Common Files
        public static readonly string DataDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutoShutdown");

        public static string LogFile { get { return Path.Combine(DataDir, "AutoShutdown.log"); } }
        public static string TasksFile { get { return Path.Combine(DataDir, "tasks.ini"); } }
        public static string ControlFile { get { return Path.Combine(DataDir, "control.txt"); } }

        // 标记文件：存在表示系统里待处理的关机是本程序定时发起的（可安全取消），内容为发起来源
        public static string MarkerFile { get { return Path.Combine(DataDir, "timed-shutdown.marker"); } }
    }

    internal static class Day
    {
        public static string Key(DateTime now)
        {
            return now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>一个关机任务：dialog 提醒窗口、warn 系统消息、shutdown 关机（均为 0 点起的分钟数）。
    /// 内置常驻任务（Builtin=true，固定 22:30/22:35/22:40）始终存在、不可删除，key pass 只对它生效。</summary>
    internal sealed class ShutdownTask
    {
        public int Dialog;
        public int Warn;
        public int Shutdown;
        public bool Enabled = true;
        public bool Builtin;

        public ShutdownTask() { }

        public ShutdownTask(int dialog, int warn, int shutdown, bool enabled = true)
        {
            Dialog = ((dialog % 1440) + 1440) % 1440;
            Warn = ((warn % 1440) + 1440) % 1440;
            Shutdown = ((shutdown % 1440) + 1440) % 1440;
            Enabled = enabled;
        }

        public static ShutdownTask MakeBuiltin()
        {
            return new ShutdownTask(Settings.DefaultDialogMinute, Settings.DefaultWarnMinute, Settings.DefaultShutdownMinute, true)
            { Builtin = true };
        }

        public bool IsBuiltin
        {
            get
            {
                return Builtin ||
                    (Shutdown == Settings.DefaultShutdownMinute && Warn == Settings.DefaultWarnMinute && Dialog == Settings.DefaultDialogMinute);
            }
        }

        public string Line()
        {
            return "task=" + (Enabled ? 1 : 0) + "," + Dialog.ToString(CultureInfo.InvariantCulture) + "," +
                Warn.ToString(CultureInfo.InvariantCulture) + "," + Shutdown.ToString(CultureInfo.InvariantCulture) +
                (Builtin ? ",builtin" : "");
        }

        public string Text()
        {
            return (IsBuiltin ? "[内置] " : "") + Settings.TimeText(Dialog) + " 提醒 · " + Settings.TimeText(Warn) + " 消息 · " + Settings.TimeText(Shutdown) + " 关机";
        }

        public static ShutdownTask Parse(string text)
        {
            try
            {
                string[] p = text.Split(',');
                if (p.Length < 4) return null;
                int enabled, dialog, warn, shutdown;
                if (!int.TryParse(p[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out enabled)) return null;
                if (!int.TryParse(p[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out dialog)) return null;
                if (!int.TryParse(p[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out warn)) return null;
                if (!int.TryParse(p[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out shutdown)) return null;
                if (dialog < 0 || dialog > 1439 || warn < 0 || warn > 1439 || shutdown < 0 || shutdown > 1439) return null;
                bool builtin = p.Length >= 5 && string.Equals(p[4].Trim(), "builtin", StringComparison.OrdinalIgnoreCase);
                return new ShutdownTask(dialog, warn, shutdown, enabled != 0) { Builtin = builtin };
            }
            catch { return null; }
        }
    }

    /// <summary>全部关机任务（C:\ProgramData\AutoShutdown\tasks.ini）。文件不存在时用默认任务 22:30/22:35/22:40。</summary>
    internal static class TaskStore
    {
        public static List<ShutdownTask> Load()
        {
            var list = new List<ShutdownTask>();
            try
            {
                if (File.Exists(AppInfo.TasksFile))
                {
                    foreach (string raw in File.ReadAllLines(AppInfo.TasksFile, Encoding.UTF8))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        if (!string.Equals(line.Substring(0, eq).Trim(), "task", StringComparison.OrdinalIgnoreCase)) continue;
                        ShutdownTask t = ShutdownTask.Parse(line.Substring(eq + 1));
                        if (t != null) list.Add(t);
                    }
                }
            }
            catch { }
            // 内置常驻任务（22:30/22:35/22:40）必须始终存在：文件里没有就补上，并标记为内置
            bool hasBuiltin = false;
            foreach (ShutdownTask t in list)
            {
                if (t.IsBuiltin) { t.Builtin = true; hasBuiltin = true; break; }
            }
            if (!hasBuiltin)
            {
                list.Insert(0, ShutdownTask.MakeBuiltin());
                Save(list);
            }
            return list;
        }

        public static void Save(List<ShutdownTask> tasks)
        {
            try
            {
                if (!Directory.Exists(AppInfo.DataDir)) Directory.CreateDirectory(AppInfo.DataDir);
                var sb = new StringBuilder();
                sb.AppendLine("# AutoShutdown 关机任务：task=启用,提醒时间,系统消息时间,关机时间（从 0 点起的分钟数）");
                bool hasBuiltin = false;
                foreach (ShutdownTask t in tasks) if (t.IsBuiltin) { hasBuiltin = true; break; }
                if (!hasBuiltin) sb.AppendLine(ShutdownTask.MakeBuiltin().Line());
                foreach (ShutdownTask t in tasks)
                {
                    // 内置任务始终带 builtin 标记写入，保证下次读回仍被识别为内置（即使旧文件没有该标记）
                    if (t.IsBuiltin) { t.Builtin = true; }
                    sb.AppendLine(t.Line());
                }
                File.WriteAllText(AppInfo.TasksFile, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        public static List<ShutdownTask> Enabled(List<ShutdownTask> tasks)
        {
            var list = new List<ShutdownTask>();
            foreach (ShutdownTask t in tasks) if (t.Enabled) list.Add(t);
            return list;
        }

        /// <summary>旧版 AutoShutdown.ini（dialog/warn/shutdown 单时间）迁移为默认任务。</summary>
        public static void MigrateLegacy(string legacyIni)
        {
            try
            {
                if (File.Exists(AppInfo.TasksFile) || !File.Exists(legacyIni)) return;
                int dialog = Settings.DefaultDialogMinute, warn = Settings.DefaultWarnMinute, shutdown = Settings.DefaultShutdownMinute;
                foreach (string raw in File.ReadAllLines(legacyIni, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    int v;
                    if (!int.TryParse(line.Substring(eq + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) continue;
                    switch (line.Substring(0, eq).Trim().ToLowerInvariant())
                    {
                        case "dialog": dialog = v; break;
                        case "warn": warn = v; break;
                        case "shutdown": shutdown = v; break;
                    }
                }
                var list = new List<ShutdownTask>();
                // 旧版迁移：保留旧时间；若正好是默认 22:30/22:35/22:40，则视为内置常驻任务
                var migrated = new ShutdownTask(dialog, warn, shutdown);
                if (migrated.IsBuiltin) migrated.Builtin = true;
                list.Add(migrated);
                if (!migrated.IsBuiltin) list.Add(ShutdownTask.MakeBuiltin());
                Save(list);
                try { File.Delete(legacyIni); } catch { }
            }
            catch { }
        }
    }

    /// <summary>
    /// key 状态（C:\ProgramData\AutoShutdown\control.txt）：
    ///   date=yyyy-MM-dd   操作日期；按天有效的项（skipToday、pass）只对当天生效，第二天自动失效
    ///   paused=1          全部任务被暂停（key 2c0l2a8s1s7d）——持久，不随日期/重启自动恢复，只有 key 2c0s1h017666 才能解除
    ///   skipToday=1       跳过当日计划（key pause）——按天有效，第二天自动恢复；key continue 解除
    ///   passtasks=...     key pass 指定的内置常驻任务（提醒,消息,关机），当天关机延迟到 22:45
    /// </summary>
    internal sealed class DayState
    {
        public string Date = "";
        public bool Paused;      // 持久暂停（2c0l2a8s1s7d 设置，2c0s1h017666 清除）
        public bool SkipToday;   // 当日跳过（pause 设置，continue 清除；换日失效）
        public List<ShutdownTask> PassTasks = new List<ShutdownTask>();

        /// <summary>读取当前有效的 key 状态：当日项换日后自动失效，持久暂停位保留。</summary>
        public static DayState LoadToday()
        {
            DayState s = Load();
            if (!string.Equals(s.Date, Day.Key(DateTime.Now), StringComparison.Ordinal))
            {
                // 换天：当日项清零，但持久暂停位保留（否则暂停的任务会在第二天自动恢复）
                s.Date = Day.Key(DateTime.Now);
                s.SkipToday = false;
                s.PassTasks = new List<ShutdownTask>();
            }
            return s;
        }

        private static string TaskSig(ShutdownTask t)
        {
            return t.Dialog.ToString(CultureInfo.InvariantCulture) + "," + t.Warn.ToString(CultureInfo.InvariantCulture) + "," + t.Shutdown.ToString(CultureInfo.InvariantCulture);
        }

        public static DayState Load()
        {
            var s = new DayState();
            try
            {
                if (!File.Exists(AppInfo.ControlFile)) return s;
                foreach (string raw in File.ReadAllLines(AppInfo.ControlFile, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    if (k == "date") s.Date = v;
                    else if (k == "paused") s.Paused = v == "1";
                    else if (k == "skiptoday") s.SkipToday = v == "1";
                    // 兼容旧版 control.txt：pause=1（旧语义“暂停”）按持久暂停处理，skip=1（旧语义“跳过今日”）按当日跳过处理
                    else if (k == "pause") s.Paused = v == "1";
                    else if (k == "skip") s.SkipToday = v == "1";
                    else if (k == "pass" && v == "1")
                    {
                        // 旧版（单任务）control.txt：pass=1 表示 22:30~22:40 的默认任务延迟；按默认任务近似还原
                        s.PassTasks.Add(new ShutdownTask(Settings.DefaultDialogMinute, Settings.DefaultWarnMinute, Settings.DefaultShutdownMinute));
                    }
                    else if (k == "passminute")
                    {
                        int pm;
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out pm) &&
                            pm >= Settings.PassWindowStart && pm <= Settings.PassWindowEnd)
                            s.PassTasks.Add(new ShutdownTask(pm - 5, pm - 5, pm));
                    }
                    else if (k == "passtasks" && v.Length > 0)
                    {
                        foreach (string sig in v.Split(';'))
                        {
                            string[] p = sig.Split(',');
                            int d, w, sh;
                            if (p.Length == 3 &&
                                int.TryParse(p[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out d) &&
                                int.TryParse(p[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out w) &&
                                int.TryParse(p[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out sh))
                                s.PassTasks.Add(new ShutdownTask(d, w, sh));
                        }
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                if (!Directory.Exists(AppInfo.DataDir)) Directory.CreateDirectory(AppInfo.DataDir);
                var sb = new StringBuilder();
                sb.AppendLine("date=" + Date);
                sb.AppendLine("paused=" + (Paused ? "1" : "0"));
                sb.AppendLine("skipToday=" + (SkipToday ? "1" : "0"));
                var parts = new List<string>();
                foreach (ShutdownTask t in PassTasks) parts.Add(TaskSig(t));
                sb.AppendLine("passtasks=" + string.Join(";", parts.ToArray()));
                File.WriteAllText(AppInfo.ControlFile, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        /// <summary>该任务的关机时间今天是否被 key pass 延迟到 22:45（只对内置常驻任务生效）。</summary>
        public bool IsPassTask(ShutdownTask t)
        {
            if (t == null || !t.IsBuiltin) return false;
            foreach (ShutdownTask p in PassTasks)
            {
                if (p.Dialog == t.Dialog && p.Warn == t.Warn && p.Shutdown == t.Shutdown) return true;
            }
            return false;
        }

        public bool HasAnyPass { get { return PassTasks.Count > 0; } }
    }

    internal static class Logger
    {
        private static readonly object Gate = new object();

        public static void Info(string message) { Write("INFO", message); }
        public static void Warn(string message) { Write("WARN", message); }
        public static void Error(string message) { Write("ERROR", message); }

        private static void Write(string level, string message)
        {
            lock (Gate)
            {
                try
                {
                    if (!Directory.Exists(AppInfo.DataDir)) Directory.CreateDirectory(AppInfo.DataDir);
                    if (File.Exists(AppInfo.LogFile) && new FileInfo(AppInfo.LogFile).Length > 1024 * 1024)
                    {
                        string old = AppInfo.LogFile + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(AppInfo.LogFile, old);
                    }
                    string line = string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm:ss} [{1}] {2}{3}",
                        DateTime.Now, level, message, Environment.NewLine);
                    File.AppendAllText(AppInfo.LogFile, line, Encoding.UTF8);
                }
                catch
                {
                    // 日志失败不影响主流程
                }
            }
        }
    }

    internal static class Native
    {
        public const uint SMTO_ABORTIFHUNG = 0x0002;
        public static readonly IntPtr HWND_BROADCAST = new IntPtr(0xffff);

        public const int WM_APP = 0x8000, WM_DESTROY = 0x0002;
        public const int MB_OK = 0, MB_ICONWARNING = 0x30;
        public const uint TOKEN_QUERY = 0x0008, TOKEN_ADJUST_PRIVILEGES = 0x0020;
        public const int SE_PRIVILEGE_ENABLED = 0x00000002;
        public const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint SHTDN_REASON_MAJOR_APPLICATION = 0x00040000;
        public const uint SHTDN_REASON_MINOR_MAINTENANCE = 0x00000001;
        public const uint SHTDN_REASON_FLAG_PLANNED = 0x80000000;

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX, ptY;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WNDCLASSEX
        {
            public int cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public IntPtr lpszMenuName;
            public IntPtr lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct TOKEN_PRIVILEGES
        {
            public int PrivilegeCount;
            public long Luid;
            public int Attributes;
        }

        public delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int RegisterWindowMessage(string message);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")] public static extern IntPtr DispatchMessage(ref MSG msg);
        [DllImport("user32.dll")] public static extern void PostQuitMessage(int exitCode);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool WTSSendMessage(IntPtr server, int sessionId, string title, int titleLength,
            string message, int messageLength, int style, int timeout, out int response, bool wait);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        public static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);
        [DllImport("wtsapi32.dll")] public static extern void WTSFreeMemory(IntPtr buffer);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool SetProcessShutdownParameters(uint level, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string moduleName);
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(int access, bool inherit, int processId);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder buffer, ref int size);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool InitiateSystemShutdownEx(string machineName, string message, int timeout,
            bool forceAppsClosed, bool rebootAfterShutdown, uint reason);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern int AbortSystemShutdown(string machineName);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool LookupPrivilegeValue(string system, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState,
            int bufferLength, IntPtr previousState, IntPtr returnLength);
    }

    // ------------------------------------------------------------------ 关机控制

    internal static class ShutdownController
    {
        private static readonly object Gate = new object();
        private static bool _privilegeTried;

        /// <summary>启用本进程的 SeShutdownPrivilege（普通用户进程默认带此特权但处于禁用状态）。</summary>
        public static void EnableShutdownPrivilege()
        {
            if (_privilegeTried) return;
            _privilegeTried = true;
            try
            {
                IntPtr token;
                if (!Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TOKEN_QUERY | Native.TOKEN_ADJUST_PRIVILEGES, out token)) return;
                try
                {
                    long luid;
                    if (Native.LookupPrivilegeValue(null, "SeShutdownPrivilege", out luid))
                    {
                        var tp = new Native.TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = Native.SE_PRIVILEGE_ENABLED };
                        Native.AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                    }
                }
                finally { Native.CloseHandle(token); }
            }
            catch { }
        }

        /// <summary>取消系统里“本程序发起”的待处理关机（标记文件存在才取消，不影响用户自己发起的关机）。</summary>
        public static void AbortOwnPendingShutdown(string why)
        {
            bool did = false;
            lock (Gate)
            {
                try
                {
                    if (File.Exists(AppInfo.MarkerFile))
                    {
                        did = true;
                        Native.AbortSystemShutdown(null);
                        try { File.Delete(AppInfo.MarkerFile); } catch { }
                    }
                }
                catch { }
            }
            if (did) Logger.Info("取消本程序挂起的关机（" + why + "）");
        }

        /// <summary>
        /// 停止所有“正在计划的关机任务”：无论关机由谁发起（本程序倒计时或 shutdown /s），
        /// 都调用 AbortSystemShutdown 取消并删除本程序标记。返回是否确实取消了待处理关机。
        /// </summary>
        public static bool CancelAllPending(string why)
        {
            bool wasPending = File.Exists(AppInfo.MarkerFile);
            bool cancelled;
            lock (Gate)
            {
                EnableShutdownPrivilege();
                cancelled = Native.AbortSystemShutdown(null) != 0;
                try { if (File.Exists(AppInfo.MarkerFile)) File.Delete(AppInfo.MarkerFile); } catch { }
            }
            Logger.Info("停止正在计划的关机（" + why + "）：" + (cancelled ? "已取消系统里的待处理关机" : (wasPending ? "本程序标记存在，但系统已没有待处理关机" : "系统里没有待处理的关机")));
            return cancelled || wasPending;
        }

        /// <summary>发起关机：graceSeconds 秒后关机（0 = 立即）；grace > 0 时桌面显示可取消的倒计时。</summary>
        public static bool RequestShutdown(int graceSeconds, string message, string kind, out string error)
        {
            error = null;
            lock (Gate)
            {
                EnableShutdownPrivilege();
                if (graceSeconds < 0) graceSeconds = 0;
                if (graceSeconds > 300) graceSeconds = 300;
                if (Native.InitiateSystemShutdownEx(null, message, graceSeconds, false, false,
                    Native.SHTDN_REASON_MAJOR_APPLICATION | Native.SHTDN_REASON_MINOR_MAINTENANCE | Native.SHTDN_REASON_FLAG_PLANNED))
                {
                    try
                    {
                        if (!Directory.Exists(AppInfo.DataDir)) Directory.CreateDirectory(AppInfo.DataDir);
                        File.WriteAllText(AppInfo.MarkerFile, kind, Encoding.UTF8);
                    }
                    catch { }
                    return true;
                }
                int code = Marshal.GetLastWin32Error();
                error = "InitiateSystemShutdownEx 失败，错误码 " + code + "（" + new Win32Exception(code).Message + "）";
                return false;
            }
        }
    }

    // ------------------------------------------------------------------ 提醒窗口

    internal sealed class ReminderForm : Form
    {
        private readonly Label _countLabel;
        private readonly DateTime _deadline;
        private readonly int _warnMinute;
        private readonly bool _isPass;
        private readonly System.Windows.Forms.Timer _timer;

        public ReminderForm(string shutdownTimeText, DateTime deadline, int warnMinute, bool isPass)
        {
            _deadline = deadline;
            _warnMinute = warnMinute;
            _isPass = isPass;
            Text = "定时关机提醒";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            TopMost = true;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(580, 320);
            Font = new Font("Microsoft YaHei UI", 10.5F);
            BackColor = Color.White;

            var accent = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Color.FromArgb(255, 138, 0) };
            accent.Controls.Add(new Label
            {
                Text = "关机提醒",
                ForeColor = Color.White,
                Font = new Font("Microsoft YaHei UI", 22F, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(20, 10)
            });
            Controls.Add(accent);

            Controls.Add(new Label
            {
                Text = "您的电脑将在 " + shutdownTimeText + " 自动关闭。",
                Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold),
                ForeColor = Color.FromArgb(32, 32, 32),
                AutoSize = true,
                Location = new Point(24, 84)
            });

            _countLabel = new Label
            {
                Font = new Font("Microsoft YaHei UI", 12F),
                ForeColor = Color.FromArgb(200, 60, 0),
                AutoSize = true,
                Location = new Point(24, 138)
            };
            Controls.Add(_countLabel);

            string note = isPass
                ? "（key pass 已生效：本次关机时间延迟到 22:45，届时电脑将直接关闭。）"
                : Settings.TimeText(warnMinute) + " 会再次发送“还有5分钟关机”的系统消息；到关机时间将立即关机。";
            Controls.Add(new Label
            {
                Text = "请及时保存您的工作。\r\n" + note,
                ForeColor = Color.FromArgb(90, 90, 90),
                AutoSize = true,
                Location = new Point(24, 176)
            });

            var ok = new Button { Text = "我知道了", Size = new Size(130, 38), Location = new Point(ClientSize.Width - 160, ClientSize.Height - 60) };
            ok.Click += (s, e) => Close();
            Controls.Add(ok);
            AcceptButton = ok;
            CancelButton = ok;

            _timer = new System.Windows.Forms.Timer { Interval = 250 };
            _timer.Tick += (s, e) => OnTick();
            _timer.Start();
        }

        private void OnTick()
        {
            TimeSpan left = _deadline - DateTime.Now;
            if (left <= TimeSpan.Zero)
            {
                _countLabel.Text = "关机时间已到。";
                return;
            }
            int total = (int)Math.Ceiling(left.TotalSeconds);
            _countLabel.Text = string.Format(CultureInfo.InvariantCulture, "距离关机还有 {0} 分 {1:00} 秒", total / 60, total % 60);
        }
    }

    internal static class DialogThread
    {
        /// <summary>在独立 STA 线程中弹出提醒窗口（不阻塞调用方）。</summary>
        public static void ShowReminder(string shutdownTimeText, DateTime deadline, int warnMinute, bool isPass)
        {
            var t = new Thread(() =>
            {
                try
                {
                    using (var form = new ReminderForm(shutdownTimeText, deadline, warnMinute, isPass))
                    {
                        Application.Run(form);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error("显示提醒窗口失败：" + ex.Message);
                }
            });
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }
    }

    // ------------------------------------------------------------------ 系统消息

    internal static class Messaging
    {
        private static bool IsSessionActive(int sid)
        {
            try
            {
                IntPtr buf;
                int bytes;
                if (!Native.WTSQuerySessionInformation(IntPtr.Zero, sid, 0 /* WTSConnectState */, out buf, out bytes))
                    return true;
                try
                {
                    int state = Marshal.ReadInt32(buf);
                    return state == 0 /* WTSActive */ || state == 1 /* WTSConnected */;
                }
                finally { Native.WTSFreeMemory(buf); }
            }
            catch { return true; }
        }

        /// <summary>向一个会话的桌面发送系统消息（WTSSendMessage 弹窗，60 秒后自动关闭）。
        /// 注意：titleLength/messageLength 必须传真实字符数（不能传 -1），否则在 64 位下跨进程封送可能
        /// 读到字符串缓冲之外并触发 AccessViolationException 使进程崩溃。</summary>
        public static bool Send(int sid, string title, string message, string who)
        {
            if (!IsSessionActive(sid))
            {
                Logger.Info("会话 " + sid + " 当前未处于交互状态，跳过系统消息（" + who + "）。");
                return false;
            }
            if (title == null) title = "";
            if (message == null) message = "";
            int response;
            bool ok;
            try
            {
                ok = Native.WTSSendMessage(IntPtr.Zero, sid, title, title.Length, message, message.Length,
                    Native.MB_OK | Native.MB_ICONWARNING, 60, out response, false);
            }
            catch (Exception ex)
            {
                // 兜底：WTS 调用异常不能把整个程序带崩
                Logger.Error("向会话 " + sid + " 发送系统消息抛出异常：" + ex.Message + "（" + who + "）");
                return false;
            }
            if (ok)
                Logger.Info("已向会话 " + sid + " 发送系统消息（" + who + "）。");
            else
            {
                int code = Marshal.GetLastWin32Error();
                Logger.Warn("向会话 " + sid + " 发送系统消息失败，错误码 " + code + "（" + new Win32Exception(code).Message + "）（" + who + "）" +
                    (code == 5 ? "；请以管理员身份运行一次程序，可让所有登录用户都收到。" : ""));
            }
            return ok;
        }

        /// <summary>枚举有交互桌面的会话：所有 explorer 所在会话 + 当前会话（当前会话排第一）。</summary>
        public static List<int> GetInteractiveSessions()
        {
            var sessions = new List<int>();
            int current = Process.GetCurrentProcess().SessionId;
            try
            {
                foreach (Process p in Process.GetProcessesByName("explorer"))
                {
                    try
                    {
                        int sid = p.SessionId;
                        if (sid != 0 && !sessions.Contains(sid)) sessions.Add(sid);
                    }
                    catch { }
                }
            }
            catch { }
            if (current != 0)
            {
                sessions.Remove(current);
                sessions.Insert(0, current);
            }
            return sessions;
        }

        public static int MinutesUntilShutdown(DateTime now, int shutdownMinute)
        {
            DateTime t = now.Date.AddMinutes(shutdownMinute);
            if (t < now.AddSeconds(-60)) t = t.AddDays(1);
            int minutes = (int)Math.Ceiling((t - now).TotalMinutes - 0.0001);
            if (minutes < 1) minutes = 1;
            return minutes;
        }

        public static string ComposeWarnMessage(int minutes)
        {
            return "您的电脑将在 " + minutes + " 分钟后关机，请尽快保存您的工作！";
        }
    }

    // ------------------------------------------------------------------ 登录计划任务

    internal static class Tasks
    {
        public const string TaskName = "AutoShutdown";
        private const string Description = "定时关机 AutoShutdown：登录后后台运行 24 小时，按关机任务列表发送系统消息并关闭电脑（由 AutoShutdown.exe 创建）";

        public static string CurrentUser { get { return WindowsIdentity.GetCurrent().Name; } }

        /// <summary>创建/更新登录任务：用户登录时触发、延迟 20 秒、不限运行时间、电池供电也运行。
        /// 用 schtasks.exe 创建（对无类型库的 COM 对象 dynamic 绑定 NewTask 会失败），失败时再试 COM。</summary>
        public static bool Create(out string error)
        {
            error = null;
            // 1) schtasks 命令行：可靠、不依赖 COM 类型库
            try
            {
                string args = "/Create /F /SC ONLOGON /RL LIMITED /IT /DELAY 0000:20 /RU \"" + CurrentUser + "\" /TN \"" + TaskName +
                    "\" /TR \"'" + AppInfo.ExePath + "' --task\"";
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
                {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.Default, StandardErrorEncoding = Encoding.Default
                };
                using (Process p = Process.Start(psi))
                {
                    string text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    if (p.ExitCode == 0) return true;
                    error = "schtasks 退出码 " + p.ExitCode + "：" + text.Trim();
                }
            }
            catch (Exception ex)
            {
                error = "调用 schtasks 失败：" + ex.Message;
            }

            // 2) COM 备用
            try
            {
                Type svcType = Type.GetTypeFromProgID("Schedule.Service");
                if (svcType == null) { error = "系统没有计划任务服务（Schedule.Service）"; return false; }
                object svc = Activator.CreateInstance(svcType);
                dynamic s = svc;
                s.Connect();
                dynamic folder = s.GetFolder("\\");
                dynamic def = folder.NewTask(0);
                def.RegistrationInfo.Description = Description;

                dynamic trigger = def.Triggers.Create(9 /* TASK_TRIGGER_LOGON */);
                trigger.Enabled = true;
                trigger.UserId = CurrentUser;
                trigger.Delay = "PT20S";
                def.Triggers.Add(trigger);

                dynamic settings = def.Settings;
                settings.AllowDemandStart = true;
                settings.MultipleInstances = 2; // parallel
                settings.DisallowStartIfOnBatteries = false;
                settings.StopIfGoingOnBatteries = false;
                settings.StartWhenAvailable = true;
                settings.ExecutionTimeLimit = "PT0S";
                settings.Enabled = true;
                settings.Hidden = true; // 安静的后台任务：不弹窗、不抢焦点

                dynamic exec = def.Actions.Create(0 /* TASK_ACTION_EXEC */);
                exec.Path = AppInfo.ExePath;
                exec.Arguments = "--task";
                exec.WorkingDirectory = AppInfo.ExeDir;

                // TASK_CREATE_OR_UPDATE = 6，TASK_LOGON_INTERACTIVE_TOKEN = 3
                folder.RegisterTaskDefinition(TaskName, def, 6, null, null, 3, null);
                return true;
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                error = inner.Message + (inner is COMException ? "（HRESULT 0x" + ((COMException)inner).ErrorCode.ToString("X8") + "）" : "");
                return false;
            }
        }

        public static void Delete()
        {
            try
            {
                dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
                s.Connect();
                dynamic folder = s.GetFolder("\\");
                folder.DeleteTask(TaskName, 0);
            }
            catch { }
        }

        public static bool Exists()
        {
            try
            {
                dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
                s.Connect();
                dynamic folder = s.GetFolder("\\");
                dynamic t = folder.GetTask(TaskName);
                return t != null;
            }
            catch { return false; }
        }
    }

    // ------------------------------------------------------------------ 多任务执行器

    /// <summary>
    /// 按 tasks.ini 的全部启用任务执行“提醒窗口 / 系统消息 / 关机”，每个任务每项每天只执行一次。
    /// 管理程序与登录任务共用此执行器，但各有分工：
    ///   管理程序（showReminder=true）：弹出提醒窗口；到关机时间立即关闭电脑（不再有 5 分钟倒计时）。
    ///   登录任务（showReminder=false）：发送系统消息；到关机时间立即关闭电脑。
    /// 今日 key 状态：
    ///   paused（2c0l2a8s1s7d）/ skipToday（pause）：任一成立都不再执行任何任务（并取消已挂起的关机）；
    ///   paused 为持久暂停（2c0s1h017666 恢复），skipToday 为当日跳过（continue 解除 / 次日自动恢复）。
    ///   pass：只把“内置常驻任务（22:40 关机）”的关机时间改为 22:45（其他自定义任务照常）。
    /// </summary>
    internal sealed class PlanRunner
    {
        private readonly bool _showReminder;   // true = 管理程序（弹提醒窗口 / 关机）
        private readonly bool _taskProc;       // true = 登录任务（发系统消息 / 关机）
        private readonly int _sessionId;
        private readonly Dictionary<string, DateTime> _fired = new Dictionary<string, DateTime>();
        private readonly object _gate = new object();
        public PlanRunner(bool showReminder, bool taskProc)
        {
            _showReminder = showReminder;
            _taskProc = taskProc;
            _sessionId = Process.GetCurrentProcess().SessionId;
        }

        private static string Sig(ShutdownTask t)
        {
            return t.Dialog + "," + t.Warn + "," + t.Shutdown;
        }

        private static string firedKey(DateTime now, ShutdownTask t, string kind)
        {
            return Day.Key(now) + "|" + kind + "|" + Sig(t);
        }

        private bool IsFired(DateTime now, ShutdownTask t, string kind)
        {
            lock (_gate)
            {
                // 清理非今天的记录
                string prefix = Day.Key(now) + "|";
                if (_fired.Count > 200)
                {
                    var dead = new List<string>();
                    foreach (string k in _fired.Keys) if (!k.StartsWith(prefix, StringComparison.Ordinal)) dead.Add(k);
                    foreach (string k in dead) _fired.Remove(k);
                }
                return _fired.ContainsKey(firedKey(now, t, kind));
            }
        }

        private void SetFired(DateTime now, ShutdownTask t, string kind)
        {
            lock (_gate) { _fired[firedKey(now, t, kind)] = now; }
        }

        private static bool IsPassDelayed(ShutdownTask t, DayState ds)
        {
            return ds.IsPassTask(t);
        }

        /// <summary>循环体一次迭代；主循环每 200~500ms 调用。</summary>
        public void Tick(DateTime now)
        {
            List<ShutdownTask> tasks = TaskStore.Enabled(TaskStore.Load());
            DayState ds = DayState.LoadToday();
            int hm = now.Hour * 60 + now.Minute;

            // 状态的两种“停”：
            //   Paused=1     全部任务被 2c0l2a8s1s7d 持久暂停（不随换日自动恢复，需 2c0s1h017666 解除）
            //   SkipToday=1  当日计划被 pause 跳过（按天有效，continue 解除；第二天自动恢复）
            // 两者任一成立时今天什么都不做（并确保没有挂起的关机）。
            if (ds.Paused || ds.SkipToday)
            {
                if (File.Exists(AppInfo.MarkerFile))
                    ShutdownController.CancelAllPending(ds.Paused ? "key 2c0l2a8s1s7d" : "key pause");
                return;
            }

            // 排序：按关机时间先后处理，保证先到的任务先响应
            var sorted = new List<ShutdownTask>(tasks);
            sorted.Sort((a, b) => a.Shutdown.CompareTo(b.Shutdown));

            foreach (ShutdownTask t in sorted)
            {
                bool pass = IsPassDelayed(t, ds);
                int shutdownMinute = pass ? Settings.PassShutdownMinute : t.Shutdown;
                DateTime shutdownMoment = now.Date.AddMinutes(shutdownMinute);
                DateTime warnMoment = now.Date.AddMinutes(t.Warn);
                DateTime dialogMoment = now.Date.AddMinutes(t.Dialog);

                // 只在“关机时间到后的小窗口内”触发关机，避免程序在任务已过点很久后启动时补执行关机
                // （例如 20:11 打开程序时，12:50 / 18:10 这些已过点任务不会立刻把电脑关掉）。
                // 关机窗口内（默认 90 秒）到点即关；程序在窗口外启动（错过该任务）则今天不再关。
                bool shutWindow = now >= shutdownMoment && now < shutdownMoment.AddSeconds(Settings.ShutdownWindowSeconds);

                // 多个任务被 pass 延迟到 22:45 时：由最早的 pass 任务执行一次关机，其他 pass 任务直接标记完成（避免重复关机）
                if (pass && shutWindow && !IsFired(now, t, "shut"))
                {
                    bool earlierOwner = false;
                    foreach (ShutdownTask other in sorted)
                    {
                        if (!ReferenceEquals(other, t) && IsPassDelayed(other, ds) && other.Shutdown < t.Shutdown && IsFired(now, other, "shut"))
                        { earlierOwner = true; break; }
                    }
                    if (earlierOwner) { SetFired(now, t, "shut"); continue; }
                }

                // --- A) 关机：到达关机时间（窗口内）立即关闭电脑 ---
                if (shutWindow && !IsFired(now, t, "shut"))
                {
                    // 与提示同分钟/刚过：先发系统消息（若还没发）
                    if (now - shutdownMoment < TimeSpan.FromSeconds(3) && !IsFired(now, t, "warn") && now >= warnMoment && warnMoment <= now)
                    {
                        if (_taskProc && hm < t.Shutdown) SendWarn(t, now, pass);
                    }

                    // key pass 延迟的内置任务 / 普通任务：到点立即关机（graceSeconds = 0）
                    bool passManaged = pass && t.Shutdown >= Settings.PassWindowStart && t.Shutdown <= Settings.PassWindowEnd;
                    if (File.Exists(AppInfo.MarkerFile))
                    {
                        SetFired(now, t, "shut");
                        Logger.Info("任务 " + t.Text() + "：已有本程序发起的关机，跳过。");
                        continue;
                    }
                    SetFired(now, t, "shut");
                    string err;
                    string kind = passManaged ? "pass" : (_showReminder ? "gui" : "task");
                    if (ShutdownController.RequestShutdown(0, "定时关机：您的电脑即将关闭。", kind, out err))
                        Logger.Info("任务 " + t.Text() + "：到达关机时间 " + Settings.TimeText(shutdownMinute) +
                            (passManaged ? "（key pass 延迟到 22:45）" : "") + "，已立即关闭电脑。");
                    else
                        Logger.Error("任务 " + t.Text() + "：到达关机时间 " + Settings.TimeText(shutdownMinute) + " 关机失败：" + err +
                            (err.Contains("1314") || err.Contains("特权") ? "（请以管理员身份运行一次程序）" : ""));
                    continue;
                }

                // --- C) 系统消息（登录任务负责）：按任务原计划时间（warn 到原关机时间）发一次。
                //     若该任务被 pass 延迟（预计 22:45 关机），消息里说明延迟后的分钟数 ---
                if (_taskProc && now >= warnMoment && hm < t.Shutdown && !IsFired(now, t, "warn"))
                {
                    SendWarn(t, now, pass);
                }

                // --- D) 提醒窗口（管理程序，仅桌面会话） ---
                if (_showReminder && now >= dialogMoment && now <= dialogMoment.AddMinutes(2) && !IsFired(now, t, "dialog"))
                {
                    SetFired(now, t, "dialog");
                    DateTime deadline2 = now.Date.AddMinutes(shutdownMinute);
                    if (deadline2 <= now) deadline2 = deadline2.AddDays(1);
                    Logger.Info("任务 " + t.Text() + "：到达提醒时间 " + Settings.TimeText(t.Dialog) + "，弹出提醒窗口（关机时间 " + Settings.TimeText(shutdownMinute) + (pass ? "，pass 延迟到 22:45" : "") + "）。");
                    DialogThread.ShowReminder(Settings.TimeText(shutdownMinute), deadline2, t.Warn, pass);
                }
            }
        }

        private void SendWarn(ShutdownTask t, DateTime now, bool pass)
        {
            SetFired(now, t, "warn");
            // 消息里的“还有几分钟”：按实际关机时间（pass 延迟时就是 22:45）
            int shutdownMinute = pass ? Settings.PassShutdownMinute : t.Shutdown;
            DateTime shutdownTime = now.Date.AddMinutes(shutdownMinute);
            if (shutdownTime < now) shutdownTime = shutdownTime.AddDays(1);
            int minutes = (int)Math.Ceiling((shutdownTime - now).TotalMinutes - 0.0001);
            if (minutes < 1) minutes = 1;
            string message = Messaging.ComposeWarnMessage(minutes);
            Logger.Info("任务 " + t.Text() + "：到达系统消息时间 " + Settings.TimeText(t.Warn) + "，发送：" + message);
            bool any = false;
            foreach (int sid in Messaging.GetInteractiveSessions())
            {
                if (Messaging.Send(sid, "定时关机提醒", message, _showReminder ? "管理程序" : "登录任务")) any = true;
            }
            // 管理程序（桌面会话）同时弹托盘气泡，保证用户一定看到
            if (_showReminder && _balloonHost != null) _balloonHost.ShowBalloon("定时关机提醒", message);
            if (!any) Logger.Warn("系统消息没有发送成功（详见上方原因）。");
        }

        private static TrayHost _balloonHost;
        public static void SetBalloonHost(TrayHost host) { _balloonHost = host; }
    }

    // ------------------------------------------------------------------ 托盘宿主

    internal sealed class TrayHost
    {
        private readonly Native.WndProcDelegate _proc;
        private readonly IntPtr _hInstance = Native.GetModuleHandle(null);
        private IntPtr _hwnd;
        private Control _anchor;
        private NotifyIcon _notify;
        private Icon _icon;
        private ContextMenuStrip _menu;
        private bool _building;
        private readonly uint _taskbarCreated;
        private string[] _taskItems = new string[0];

        public readonly uint ExitMessage;
        public readonly uint RefreshMessage;
        public readonly uint OpenLogMessage;
        public readonly uint PlanMessage;
        public readonly uint CommandMessage;

        public readonly uint PlanItemBase = 1000; // 第 i 个任务菜单项 ID = PlanItemBase + i * 10
        public readonly uint OpenPlanId = 1900;
        public readonly uint WarnNowId = 1901;
        public readonly uint RemoveAllId = 1902;
        public readonly uint ShowWindowId = 1903;

        public IntPtr Hwnd { get { return _hwnd; } }
        public Action<uint> OnCommand;
        public Action OnRefresh;
        public Action OnExit;
        public Action OnPlan;
        public Action OnOpenLog;
        public Action OnShowWindow;

        public TrayHost()
        {
            ExitMessage = (uint)Native.RegisterWindowMessage("AutoShutdownExit");
            RefreshMessage = (uint)Native.RegisterWindowMessage("AutoShutdownRefresh");
            OpenLogMessage = (uint)Native.RegisterWindowMessage("AutoShutdownOpenLog");
            PlanMessage = (uint)Native.WM_APP + 52;
            CommandMessage = (uint)Native.WM_APP + 51;
            _taskbarCreated = (uint)Native.RegisterWindowMessage("TaskbarCreated");
            _proc = WindowProc;
        }

        public void Create()
        {
            _anchor = new Control();
            _anchor.CreateControl();

            string className = "AutoShutdownTray" + Process.GetCurrentProcess().Id;
            var wc = new Native.WNDCLASSEX();
            wc.cbSize = Marshal.SizeOf(typeof(Native.WNDCLASSEX));
            wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc);
            wc.hInstance = _hInstance;
            wc.lpszClassName = Marshal.StringToHGlobalUni(className);
            try
            {
                if (Native.RegisterClassEx(ref wc) == 0)
                    throw new InvalidOperationException("RegisterClassEx 失败，错误码 " + Marshal.GetLastWin32Error());
            }
            finally
            {
                Marshal.FreeHGlobal(wc.lpszClassName);
            }
            _hwnd = Native.CreateWindowEx(0, className, "AutoShutdown", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, _hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
                throw new InvalidOperationException("CreateWindowEx 失败，错误码 " + Marshal.GetLastWin32Error());
        }

        public void Destroy()
        {
            if (_notify != null)
            {
                _notify.Visible = false;
                _notify.Dispose();
                _notify = null;
            }
            if (_menu != null)
            {
                _menu.Dispose();
                _menu = null;
            }
            if (_icon != null)
            {
                _icon.Dispose();
                _icon = null;
            }
            if (_hwnd != IntPtr.Zero)
            {
                Native.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            if (_anchor != null)
            {
                _anchor.Dispose();
                _anchor = null;
            }
        }

        public void ShowIcon(string tooltip)
        {
            if (_notify == null)
            {
                _icon = new Icon(SystemIcons.Application, SystemInformation.SmallIconSize);
                _menu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true };
                _menu.Opening += (s, e) =>
                {
                    // 打开菜单前：先从 tasks.ini 刷新任务列表，再重建菜单（OnRefresh 会调用 SetMenuItems）
                    if (OnRefresh != null) OnRefresh(); else RebuildMenu();
                };
                _notify = new NotifyIcon { Icon = _icon, Text = ClipTip(tooltip), ContextMenuStrip = _menu };
                _notify.MouseDoubleClick += (s, e) =>
                {
                    if (e.Button == MouseButtons.Left) PostToUi(CommandMessage, new IntPtr((long)ShowWindowId));
                };
                _notify.Visible = true;
            }
            else
            {
                _notify.Text = ClipTip(tooltip);
            }
        }

        public void SetTooltip(string tooltip)
        {
            if (_notify != null) _notify.Text = ClipTip(tooltip);
        }

        public static string ClipTip(string text)
        {
            return text.Length > 63 ? text.Substring(0, 63) : text;
        }

        /// <summary>弹出托盘气泡通知。</summary>
        public void ShowBalloon(string title, string text)
        {
            if (_notify == null) return;
            try { _notify.ShowBalloonTip(15000, title, text, ToolTipIcon.Warning); }
            catch { }
        }

        public void PostToUi(uint msg, IntPtr wParam)
        {
            if (_hwnd != IntPtr.Zero) Native.PostMessage(_hwnd, msg, wParam, IntPtr.Zero);
        }

        public void SetMenuItems(string[] taskItems)
        {
            _taskItems = taskItems ?? new string[0];
            if (_menu != null) RebuildMenu();
        }

        /// <summary>菜单每次打开时重建（按当前任务列表刷新，任务增删后无需重启）。</summary>
        private void RebuildMenu()
        {
            if (_menu == null || _building) return;
            _menu.Items.Clear();
            _building = true;
            try
            {
                // 打开菜单时也把任务列表刷新到最新（从 tasks.ini 重新读取）；不在这里调用 OnRefresh，
                // 由 NotifyIcon 的 Opening 事件在菜单显示前刷新（见 ShowIcon），避免重入。
                for (int i = 0; i < _taskItems.Length; i++)
                {
                    int idx = i;
                    var mi = new ToolStripMenuItem(_taskItems[i]);
                    mi.Click += (s, e) => RaiseCommand(PlanItemBase + (uint)idx * 10);
                    _menu.Items.Add(mi);
                }
                if (_taskItems.Length > 0) _menu.Items.Add(new ToolStripSeparator());

                var plan = new ToolStripMenuItem("管理任务（添加/删除/编辑）…");
                plan.Click += (s, e) => RaiseCommand(OpenPlanId);
                _menu.Items.Add(plan);

                var warnNow = new ToolStripMenuItem("立即发送系统消息（测试）");
                warnNow.Click += (s, e) => RaiseCommand(WarnNowId);
                _menu.Items.Add(warnNow);

                var show = new ToolStripMenuItem("显示计划窗口");
                show.Click += (s, e) => RaiseCommand(ShowWindowId);
                _menu.Items.Add(show);

                _menu.Items.Add(new ToolStripSeparator());

                var exit = new ToolStripMenuItem("退出托盘提醒（登录任务仍会发消息并关机）");
                exit.Click += (s, e) => RaiseCommand(ExitMessage);
                _menu.Items.Add(exit);

                var removeAll = new ToolStripMenuItem("卸载全部（删除登录任务，不再自动提醒和关机）");
                removeAll.Click += (s, e) => RaiseCommand(RemoveAllId);
                _menu.Items.Add(removeAll);
            }
            finally
            {
                _building = false;
            }
        }

        private void RaiseCommand(uint id)
        {
            if (_building) return;
            PostToUi(CommandMessage, new IntPtr((long)id));
        }

        private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == ExitMessage)
            {
                Action exit = OnExit;
                if (exit != null) exit();
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
            }
            if (msg == RefreshMessage)
            {
                Action r = OnRefresh;
                if (r != null) r();
                return IntPtr.Zero;
            }
            if (msg == OpenLogMessage)
            {
                Action o = OnOpenLog;
                if (o != null) o();
                return IntPtr.Zero;
            }
            if (msg == PlanMessage)
            {
                Action p = OnPlan;
                if (p != null) p();
                return IntPtr.Zero;
            }
            if (msg == CommandMessage)
            {
                Action<uint> cmd = OnCommand;
                if (cmd != null) cmd((uint)(long)wParam);
                return IntPtr.Zero;
            }
            if (_taskbarCreated != 0 && msg == _taskbarCreated)
            {
                if (_notify != null) _notify.Visible = true; // 资源管理器重启后恢复图标
                return IntPtr.Zero;
            }
            if (msg == Native.WM_DESTROY)
            {
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
            }
            return Native.DefWindowProc(hwnd, msg, wParam, lParam);
        }
    }

    // ------------------------------------------------------------------ 程序入口

    internal static class Program
    {
        private const string MutexName = "Local\\AutoShutdown.Gui";

        private static TrayHost _host;
        private static readonly ManualResetEventSlim ExitEvent = new ManualResetEventSlim(false);
        private static Form _consoleForm;
        private static Label _statusLabel;
        private static TextBox _logBox;
        private static TextBox _keyInput;
        private static ListView _taskList;
        private static PlanRunner _runner;
        private static System.Windows.Forms.Timer _uiTimer;
        private static bool _reallyClosing;

        [STAThread]
        private static int Main(string[] args)
        {
            Options options;
            try { options = ParseArgs(args); }
            catch (ArgumentException ex)
            {
                WriteError("参数错误：" + ex.Message);
                return 2;
            }
            if (options.ShowHelp) { ShowHelp(); return 0; }

            TaskStore.MigrateLegacy(Path.Combine(AppInfo.DataDir, "AutoShutdown.ini"));
            Settings.IsAdmin = IsAdmin();

            if (options.RemoveAll) return RemoveAll();
            if (options.Task) return RunTask();
            if (options.WarnNow) return RunWarnNow();
            if (options.Key != null) return RunKeyCli(options.Key);
            return RunController();
        }

        // ------------------------------------------------------------------ 参数

        private sealed class Options
        {
            public bool ShowHelp, RemoveAll, Task, WarnNow, Quiet;
            public string Key;
        }

        private static Options ParseArgs(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                switch (a)
                {
                    case "--help": case "-h": case "/?": case "/help": case "?": o.ShowHelp = true; break;
                    case "--remove": case "-remove": case "/remove": case "--uninstall": case "-uninstall": case "/uninstall":
                        o.RemoveAll = true; break;
                    case "--task": case "-task": case "/task": o.Task = true; break;
                    case "--warn-now": case "-warn-now": case "/warn-now": o.WarnNow = true; break;
                    case "--quiet": case "-quiet": case "/quiet": o.Quiet = true; break;
                    case "--key":
                        if (i + 1 >= args.Length) throw new ArgumentException("参数 --key 缺少 key 值");
                        o.Key = args[++i];
                        break;
                    default:
                        throw new ArgumentException("无法识别的参数：" + a + "（用 --help 查看用法）");
                }
            }
            return o;
        }

        private static void ShowHelp()
        {
            Console.WriteLine(
@"定时关机 AutoShutdown（多任务版）

用法：
  AutoShutdown.exe                  打开管理窗口（计划窗口 + 托盘图标），并创建/更新登录任务
  AutoShutdown.exe --remove         卸载：退出托盘提醒、取消挂起关机，并删除登录任务
  AutoShutdown.exe --warn-now       立即发送一次“还有 N 分钟关机”的系统消息（测试用）
  AutoShutdown.exe --key KEY        快捷管理（KEY = pass / pause / 2c0l2a8s1s7d / 2c0s1h017666 / continue）
  AutoShutdown.exe --help           显示本帮助

任务（每天执行，可在计划窗口的任务列表中添加/编辑/删除/启用，多个时间段）：
  每个任务有自己的：提醒窗口时间 dialog、系统消息时间 warn、关机时间 shutdown。
  默认任务：22:30 提醒窗口 → 22:35 系统消息 → 22:40 立即关闭电脑（到点立即关机，不再等待 5 分钟）。

快捷管理 key（计划窗口输入栏，回车或点“执行”，结果弹窗提示）：
  pass            只对内置常驻任务（22:40 关机，当前时间在其时间段内）生效：把它的关机时间延迟到 22:45（当日有效）
  pause           跳过当日计划（按天有效，第二天自动恢复；key continue 可解除）
  continue        解除当日的计划跳过
  2c0l2a8s1s7d    暂停全部已有任务（持久暂停，不随日期/重启自动恢复）
  2c0s1h017666    恢复被 2c0l2a8s1s7d 暂停的全部任务

文件：
  C:\ProgramData\AutoShutdown\tasks.ini      任务列表
  C:\ProgramData\AutoShutdown\control.txt    今日 key 状态
  C:\ProgramData\AutoShutdown\AutoShutdown.log   日志");
        }

        // ------------------------------------------------------------------ 工具

        private static bool IsAdmin()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static bool IsInteractiveSession()
        {
            try { return Environment.UserInteractive && Process.GetCurrentProcess().SessionId != 0; }
            catch { return Environment.UserInteractive; }
        }

        private static bool OtherInstanceRunning()
        {
            int own = Process.GetCurrentProcess().Id;
            try
            {
                foreach (Process p in Process.GetProcessesByName("AutoShutdown"))
                {
                    if (p.Id == own) continue;
                    IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        var sb = new StringBuilder(1024);
                        int size = sb.Capacity;
                        if (!Native.QueryFullProcessImageName(h, 0, sb, ref size)) continue;
                        if (string.Equals(sb.ToString(), AppInfo.ExePath, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    finally { Native.CloseHandle(h); }
                }
            }
            catch { }
            return false;
        }

        private static void ConsoleLine(string text)
        {
            try { Console.WriteLine(text); } catch { }
        }

        private static void WriteError(string text)
        {
            try { Console.Error.WriteLine(text); } catch { }
        }

        private static void StartThread(ThreadStart body)
        {
            var t = new Thread(body) { IsBackground = true, Name = body.Method.Name };
            t.Start();
        }

        private static int RemoveAll()
        {
            uint msg = (uint)Native.RegisterWindowMessage("AutoShutdownExit");
            if (msg != 0)
            {
                IntPtr result;
                Native.SendMessageTimeout(Native.HWND_BROADCAST, msg, IntPtr.Zero, IntPtr.Zero, Native.SMTO_ABORTIFHUNG, 3000, out result);
                for (int i = 0; i < 30 && OtherInstanceRunning(); i++) Thread.Sleep(100);
            }
            ShutdownController.CancelAllPending("卸载");
            Tasks.Delete();
            try { using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)) { if (key != null) key.DeleteValue("AutoShutdown", false); } } catch { }
            ConsoleLine("已卸载：已退出托盘程序、取消挂起的关机，并删除登录任务 " + Tasks.TaskName + "。");
            return 0;
        }

        private static int RunWarnNow()
        {
            List<ShutdownTask> tasks = TaskStore.Enabled(TaskStore.Load());
            DateTime now = DateTime.Now;
            ShutdownTask next = null; int best = int.MaxValue;
            foreach (ShutdownTask t in tasks)
            {
                if (now.Hour * 60 + now.Minute > t.Warn) continue; // 只选还没到消息时间的任务
                int m = Messaging.MinutesUntilShutdown(now, t.Shutdown);
                if (m < best) { best = m; next = t; }
            }
            if (next == null && tasks.Count > 0) next = tasks[0];
            if (next == null)
            {
                ConsoleLine("没有启用的任务，无法发送系统消息。");
                return 1;
            }
            string message = Messaging.ComposeWarnMessage(best);
            bool any = false;
            foreach (int sid in Messaging.GetInteractiveSessions())
                if (Messaging.Send(sid, "定时关机提醒", message, "手动测试")) any = true;
            ConsoleLine((any ? "已发送：" : "发送失败（详见日志）：") + message);
            return any ? 0 : 1;
        }

        // ------------------------------------------------------------------ 登录任务主体（--task）

        private static int RunTask()
        {
            int session = Process.GetCurrentProcess().SessionId;
            Logger.Info("登录任务启动（" + Tasks.CurrentUser + "，会话 " + session + "，管理员 " + Settings.IsAdmin + "），" + DescribeAllTasks());
            DateTime endTime = DateTime.Now.AddHours(24);
            var runner = new PlanRunner(false, true);
            while (DateTime.Now < endTime)
            {
                try { runner.Tick(DateTime.Now); }
                catch (Exception ex) { Logger.Error("登录任务异常：" + ex.Message); }
                Thread.Sleep(500);
            }
            Logger.Info("登录任务已运行 24 小时，退出（下次登录会重新启动）。");
            return 0;
        }

        private static string DescribeAllTasks()
        {
            List<ShutdownTask> tasks = TaskStore.Enabled(TaskStore.Load());
            var sb = new StringBuilder();
            foreach (ShutdownTask t in tasks) sb.Append(sb.Length == 0 ? "" : "；").Append(t.Text());
            return "任务：" + (sb.Length == 0 ? "（无启用任务）" : sb.ToString());
        }

        // ------------------------------------------------------------------ 快捷管理 key

        private static string ExecuteKey(string raw)
        {
            string key = (raw ?? "").Trim().ToLowerInvariant();
            DateTime now = DateTime.Now;

            if (key == "pass")
            {
                // key pass 只对“内置常驻任务”（22:30 提醒 · 22:35 消息 · 22:40 关机）生效，且要求当前时间
                // 已进入该任务的时间段（提醒时间 22:30 ~ 关机时间 22:40 后 5 分钟宽限内）。
                // 其他自定义任务不受 pass 影响；22:30 之前/22:40+5 之后输入也不生效（会弹窗说明）。
                List<ShutdownTask> all = TaskStore.Load();
                var passTasks = new List<ShutdownTask>();
                int nowMinute = now.Hour * 60 + now.Minute;
                foreach (ShutdownTask t in all)
                {
                    if (!t.Enabled || !t.IsBuiltin) continue;
                    if (nowMinute < t.Dialog || nowMinute > t.Shutdown + 5) continue;
                    passTasks.Add(t);
                }
                if (passTasks.Count == 0)
                {
                    Logger.Info("key pass：内置常驻任务（22:40 关机）当前不在其时间段内或未启用，未生效。");
                    return "【pass】未生效：\r\n\r\npass 只对内置常驻任务（22:30 提醒 · 22:35 消息 · 22:40 关机）生效，\r\n" +
                        "且当前时间要在这个任务的时间段内（" + Settings.TimeText(Settings.PassWindowStart) + " 起、关机时间之后 5 分钟内）。\r\n\r\n" +
                        "当前时间 " + Settings.TimeText(nowMinute) + " 不在该时间段内，或内置任务未启用。";
                }
                DayState ds = DayState.LoadToday();
                ds.Paused = false; ds.SkipToday = false;
                // 追加保存：多次 pass（不同任务）都生效；同任务重复 pass 不重复
                foreach (ShutdownTask pt in passTasks)
                {
                    bool exists = false;
                    foreach (ShutdownTask old in ds.PassTasks)
                        if (old.Dialog == pt.Dialog && old.Warn == pt.Warn && old.Shutdown == pt.Shutdown) { exists = true; break; }
                    if (!exists) ds.PassTasks.Add(pt);
                }
                ds.Save();
                ShutdownController.CancelAllPending("key pass");
                Logger.Info("key pass：把内置常驻任务（" + DescribeTasks(passTasks) + "）的关机时间延迟到 " +
                    Settings.TimeText(Settings.PassShutdownMinute) + "。");
                string detail;
                if (now.Hour * 60 + now.Minute >= Settings.PassShutdownMinute)
                {
                    detail = "当前已超过 " + Settings.TimeText(Settings.PassShutdownMinute) + "，电脑将立即关闭。";
                    string err;
                    if (ShutdownController.RequestShutdown(0, "定时关机：您的电脑即将关闭。", "pass", out err))
                        Logger.Info("key pass：当前已超过 22:45，已立即关闭电脑。");
                    else
                        Logger.Error("key pass：立即关闭电脑失败：" + err);
                }
                else
                {
                    detail = "已取消正在进行的关机倒计时；内置常驻任务的关机时间延迟到今天 " + Settings.TimeText(Settings.PassShutdownMinute) + " 直接关闭：\r\n  " + DescribeTasks(passTasks) +
                        "\r\n\r\npass 只对内置常驻任务（22:40 关机）生效，其他自定义任务不受影响、照常执行。";
                }
                return "【pass】已执行：" + ((passTasks.Count >= 1) ? "\r\n\r\n" + detail : "");
            }

            if (key == "pause")
            {
                // pause：跳过当日计划（按天有效，第二天自动恢复；key continue 可解除）
                bool was = ShutdownController.CancelAllPending("key pause");
                DayState ds = DayState.LoadToday();
                ds.SkipToday = true;
                ds.PassTasks.Clear();
                ds.Save();
                Logger.Info("key pause：已跳过当日计划（今日不再提醒、不再发消息、不再关机）。");
                return "【pause】已执行：\r\n\r\n" + (was ? "已取消正在进行的关机倒计时；" : "") +
                    "已跳过当日计划：今天剩余的关机任务（提醒窗口、系统消息、关机）不再执行。\r\n\r\n明天自动恢复正常计划；本次可用 key continue 解除跳过。";
            }

            if (key == "2c0l2a8s1s7d")
            {
                // 2c0l2a8s1s7d：暂停已有的全部任务（持久暂停——不自动恢复，只有 2c0s1h017666 才能恢复）
                bool was = ShutdownController.CancelAllPending("key 2c0l2a8s1s7d");
                DayState ds = DayState.LoadToday();
                ds.Paused = true;
                ds.SkipToday = false;
                ds.PassTasks.Clear();
                ds.Save();
                Logger.Info("key 2c0l2a8s1s7d：已暂停全部已有任务（持久暂停，不自动恢复；需 key 2c0s1h017666 恢复）。");
                return "【2c0l2a8s1s7d】已执行：\r\n\r\n" + (was ? "已取消正在进行的关机倒计时；" : "") +
                    "已暂停全部已有任务：今天及以后都不会再执行提醒窗口、系统消息、关机。\r\n\r\n" +
                    "注意：暂停不会自动恢复（第二天也不会）；只有输入 key 2c0s1h017666 才能恢复运行。";
            }

            if (key == "2c0s1h017666")
            {
                // 2c0s1h017666：恢复被 2c0l2a8s1s7d 暂停的任务
                DayState ds = DayState.LoadToday();
                if (!ds.Paused)
                {
                    Logger.Info("key 2c0s1h017666：当前没有被暂停的任务，无需恢复。");
                    return "【2c0s1h017666】：\r\n\r\n当前没有被暂停的任务（任务运行正常）。";
                }
                ds.Paused = false;
                ds.Save();
                Logger.Info("key 2c0s1h017666：已恢复被 2c0l2a8s1s7d 暂停的全部任务。");
                return "【2c0s1h017666】已执行：\r\n\r\n已恢复被暂停的全部任务；今天剩余及以后的关机任务将按计划执行。";
            }

            if (key == "continue")
            {
                // continue：解除当日的计划跳过（pause 产生的 SkipToday）
                DayState ds = DayState.LoadToday();
                if (ds.Paused)
                {
                    Logger.Info("key continue：全部任务处于持久暂停（2c0l2a8s1s7d），continue 不能解除；请用 2c0s1h017666。");
                    return "【continue】未生效：\r\n\r\n全部任务当前处于持久暂停（由 key 2c0l2a8s1s7d 设置），continue 只能解除当日跳过。\r\n\r\n请用 key 2c0s1h017666 恢复被暂停的任务。";
                }
                if (!ds.SkipToday)
                {
                    Logger.Info("key continue：今日计划没有被跳过，无需解除。");
                    return "【continue】：\r\n\r\n今日计划没有被跳过（状态正常），无需解除。";
                }
                ds.SkipToday = false;
                ds.Save();
                Logger.Info("key continue：已解除当日的计划跳过，今日剩余任务照常执行。");
                return "【continue】已执行：\r\n\r\n已解除当日的计划跳过；今天剩余的全部关机任务（提醒窗口、系统消息、关机）将按计划继续执行。";
            }

            Logger.Warn("输入了无效的 key：" + key);
            return "无效的 key：“" + raw.Trim() + "”。\r\n\r\n可用的 key：\r\n  pass            只对内置常驻任务（22:40 关机）生效：延迟到 22:45 关机\r\n  pause           跳过当日计划（明天自动恢复）\r\n  continue        解除当日的计划跳过\r\n  2c0l2a8s1s7d    暂停全部已有任务（持久，不自动恢复）\r\n  2c0s1h017666    恢复被 2c0l2a8s1s7d 暂停的任务";
        }

        private static string DescribeTasks(List<ShutdownTask> list)
        {
            var sb = new StringBuilder();
            foreach (ShutdownTask t in list) sb.Append(sb.Length == 0 ? "" : "；").Append(t.Text());
            return sb.ToString();
        }

        private static int RunKeyCli(string rawKey)
        {
            ConsoleLine(ExecuteKey(rawKey));
            string k = rawKey.Trim().ToLowerInvariant();
            return k == "pass" || k == "pause" || k == "2c0l2a8s1s7d" || k == "2c0s1h017666" || k == "continue" ? 0 : 2;
        }

        private static void ApplyKeyFromUi()
        {
            string raw = _keyInput == null ? "" : _keyInput.Text;
            if (_keyInput != null) _keyInput.Clear();
            if ((raw ?? "").Trim().Length == 0)
            {
                MessageBox.Show("请输入 key 后再执行。", "定时关机 - 快捷管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string msg = ExecuteKey(raw);
            RefreshTasks();
            MessageBox.Show(msg, "定时关机 - 快捷管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ------------------------------------------------------------------ 管理程序（计划窗口 + 托盘）

        private static int RunController()
        {
            if (!IsInteractiveSession())
            {
                Logger.Warn("没有交互桌面，无法显示管理窗口。");
                return 0;
            }
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Logger.Error("界面线程异常：" + e.Exception.Message);
            using (Mutex instanceMutex = new Mutex(false, MutexName))
            {
                bool first;
                try { first = instanceMutex.WaitOne(0, false); }
                catch (AbandonedMutexException) { first = true; }
                if (!first)
                {
                    uint show = (uint)Native.RegisterWindowMessage("AutoShutdownShowWindow");
                    if (show != 0)
                    {
                        IntPtr result;
                        Native.SendMessageTimeout(Native.HWND_BROADCAST, show, IntPtr.Zero, IntPtr.Zero, Native.SMTO_ABORTIFHUNG, 3000, out result);
                    }
                    return 0;
                }

                try
                {
                    ShutdownController.AbortOwnPendingShutdown("程序启动清理");
                    try { using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)) { if (key != null) key.DeleteValue("AutoShutdown", false); } } catch { }

                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);

                    string taskError;
                    if (Tasks.Create(out taskError)) Logger.Info("登录任务 " + Tasks.TaskName + " 已创建/更新（登录后 20 秒启动，--task 模式）。");
                    else Logger.Error("创建登录任务失败：" + taskError);

                    Native.SetProcessShutdownParameters(0x3FF, 0);

                    _host = new TrayHost();
                    _host.Create();
                    _host.OnRefresh = () => RefreshTasks();
                    _host.OnOpenLog = OpenLog;
                    _host.OnPlan = () => ShowPlanWindow();
                    _host.OnExit = () => ExitEvent.Set();
                    _host.OnShowWindow = ShowPlanWindow;
                    _host.OnCommand = HandleMenuCommand;
                    PlanRunner.SetBalloonHost(_host);

                    _runner = new PlanRunner(true, true);
                    _host.ShowIcon(BuildTip());
                    Logger.Info("管理程序已启动。" + DescribeAllTasks());
                    RefreshTasks();

                    StartThread(ControllerLoop);

                    _consoleForm = BuildPlanForm();
                    _consoleForm.Show();
                    Native.MSG msg;
                    while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0))
                    {
                        Native.TranslateMessage(ref msg);
                        Native.DispatchMessage(ref msg);
                    }
                    return 0;
                }
                catch (Exception ex)
                {
                    Logger.Error("管理程序异常：" + ex);
                    return 1;
                }
                finally
                {
                    ExitEvent.Set();
                    try { if (_host != null) _host.Destroy(); } catch { }
                    try { instanceMutex.ReleaseMutex(); } catch { }
                }
            }
        }

        private static void ControllerLoop()
        {
            while (!ExitEvent.IsSet)
            {
                try { _runner.Tick(DateTime.Now); }
                catch (Exception ex) { Logger.Error("管理程序周期异常：" + ex.Message); }
                ExitEvent.Wait(200);
            }
        }

        private static void RefreshTasks()
        {
            UpdateTaskList();
            UpdateMenuAndTip();
            UpdateStatus();
        }

        private static void ShowPlanWindow()
        {
            if (_consoleForm == null) return;
            _consoleForm.Show();
            if (_consoleForm.WindowState == FormWindowState.Minimized) _consoleForm.WindowState = FormWindowState.Normal;
            _consoleForm.Activate();
            _consoleForm.BringToFront();
            UpdateStatus();
        }

        private static Form BuildPlanForm()
        {
            var form = new Form
            {
                Text = "定时关机 AutoShutdown（多任务）",
                StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new Size(760, 570),
                Font = new Font("Microsoft YaHei UI", 10F)
            };
            _statusLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 96,
                Padding = new Padding(12, 8, 12, 8),
                BackColor = Color.FromArgb(255, 247, 230),
                Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold),
                ForeColor = Color.FromArgb(60, 40, 0)
            };

            _taskList = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                MultiSelect = false,
                Font = new Font("Microsoft YaHei UI", 10F)
            };
            _taskList.Columns.Add("状态", 60);
            _taskList.Columns.Add("提醒窗口", 90);
            _taskList.Columns.Add("系统消息", 90);
            _taskList.Columns.Add("关机", 110);
            _taskList.Columns.Add("说明", 280);
            _taskList.DoubleClick += (s, e) => EditSelectedTask();

            var taskButtons = new Panel { Dock = DockStyle.Bottom, Height = 42 };
            var btnEdit = new Button { Text = "编辑…", Size = new Size(84, 30), Location = new Point(8, 6) };
            btnEdit.Click += (s, e) => EditSelectedTask();
            var btnToggle = new Button { Text = "启用/禁用", Size = new Size(96, 30), Location = new Point(96, 6) };
            btnToggle.Click += (s, e) => ToggleSelectedTask();
            var btnDel = new Button { Text = "删除", Size = new Size(70, 30), Location = new Point(196, 6) };
            btnDel.Click += (s, e) => DeleteSelectedTask();
            var btnAdd = new Button { Text = "添加任务…", Size = new Size(100, 30), Location = new Point(270, 6) };
            btnAdd.Click += (s, e) => AddTask();
            taskButtons.Controls.AddRange(new Control[] { btnEdit, btnToggle, btnDel, btnAdd });

            var taskPanel = new Panel { Dock = DockStyle.Top, Height = 210, Padding = new Padding(8, 4, 8, 4) };
            taskPanel.Controls.Add(_taskList);
            taskPanel.Controls.Add(taskButtons);
            taskPanel.Controls.Add(new Label { Text = "关机任务列表（可添加多个时间段；每行一个任务，双击可编辑）：", Dock = DockStyle.Top, Height = 22 });

            _logBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.White,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9F)
            };
            var logPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 2, 8, 2) };
            logPanel.Controls.Add(_logBox);
            logPanel.Controls.Add(new Label { Text = "运行日志：", Dock = DockStyle.Top, Height = 20 });

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 50 };
            var btnHide = new Button { Text = "隐藏到托盘", Size = new Size(110, 32), Location = new Point(10, 9) };
            btnHide.Click += (s, e) => form.Hide();
            var btnLog = new Button { Text = "打开日志", Size = new Size(100, 32), Location = new Point(128, 9) };
            btnLog.Click += (s, e) => OpenLog();
            var btnRefresh = new Button { Text = "刷新", Size = new Size(80, 32), Location = new Point(236, 9) };
            btnRefresh.Click += (s, e) => RefreshTasks();
            var lblTip = new Label
            {
                Text = "关闭本窗口 = 退出托盘提醒（登录任务仍在后台发送系统消息并关机）\r\n彻底取消：托盘右键 → 卸载全部",
                Location = new Point(330, 4), Size = new Size(420, 42), Font = new Font("Microsoft YaHei UI", 8.5F), ForeColor = Color.Gray
            };
            bottom.Controls.AddRange(new Control[] { btnHide, btnLog, btnRefresh, lblTip });

            var keyPanel = new Panel { Dock = DockStyle.Bottom, Height = 48, BackColor = Color.FromArgb(238, 244, 252) };
            keyPanel.Controls.Add(new Label
            {
                Text = "快捷管理 key：",
                Location = new Point(10, 13), AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 60, 120)
            });
            _keyInput = new TextBox
            {
                Location = new Point(122, 10), Size = new Size(190, 26),
                Font = new Font("Consolas", 11F)
            };
            _keyInput.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; ApplyKeyFromUi(); } };
            var btnKey = new Button { Text = "执行", Size = new Size(64, 26), Location = new Point(320, 9) };
            btnKey.Click += (s, e) => ApplyKeyFromUi();
            var lblKeyHint = new Label
            {
                Text = "pass = 内置22:40任务延迟到 22:45  |  pause = 跳过当日计划  |  continue = 解除当日跳过  |  2c0l2a8s1s7d = 暂停全部任务  |  2c0s1h017666 = 恢复暂停",
                Location = new Point(392, 15), AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 8.5F), ForeColor = Color.Gray
            };
            keyPanel.Controls.AddRange(new Control[] { _keyInput, btnKey, lblKeyHint });

            form.Controls.Add(logPanel);
            form.Controls.Add(taskPanel);
            form.Controls.Add(_statusLabel);
            form.Controls.Add(keyPanel);
            form.Controls.Add(bottom);
            form.FormClosing += (s, e) =>
            {
                if (!_reallyClosing)
                {
                    e.Cancel = true;
                    form.Hide();
                }
            };
            _uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _uiTimer.Tick += (s, e) =>
            {
                UpdateStatus();
                UpdateLog();
                // 任务文件被外部修改（或 key 的显示状态变了）时同步列表
                try
                {
                    if (TaskListStale())
                    {
                        int sel = _taskList.SelectedIndices.Count > 0 ? _taskList.SelectedIndices[0] : -1;
                        UpdateTaskList();
                        if (sel >= 0 && sel < _taskList.Items.Count) _taskList.Items[sel].Selected = true;
                        UpdateMenuAndTip();
                    }
                }
                catch { }
            };
            _uiTimer.Start();
            UpdateTaskList();
            UpdateStatus();
            UpdateLog();
            return form;
        }

        private static void UpdateTaskList()
        {
            if (_taskList == null) return;
            List<ShutdownTask> tasks = TaskStore.Load();
            DayState ds = DayState.LoadToday();
            _taskList.BeginUpdate();
            try
            {
                _taskList.Items.Clear();
                foreach (ShutdownTask t in tasks)
                {
                    var item = new ListViewItem(t.IsBuiltin ? "内置" : (t.Enabled ? "启用" : "禁用"));
                    item.SubItems.Add(Settings.TimeText(t.Dialog));
                    item.SubItems.Add(Settings.TimeText(t.Warn));
                    bool pass = ds.IsPassTask(t) && t.Enabled;
                    item.SubItems.Add(Settings.TimeText(t.Shutdown) + (pass ? " → 22:45" : ""));
                    string note = !t.Enabled ? "已禁用（不执行）" : (pass ? "已通过 key pass 延迟到 22:45 关机" : "正常");
                    if (t.IsBuiltin) note = "常驻任务，不可删除" + (t.Enabled ? "；" : "；已禁用；") + (pass ? "已通过 key pass 延迟到 22:45 关机" : "pass 仅对此任务生效");
                    item.SubItems.Add(note);
                    item.Tag = t;
                    if (!t.Enabled) item.ForeColor = Color.Gray;
                    _taskList.Items.Add(item);
                }
            }
            finally { _taskList.EndUpdate(); }
        }

        private static ShutdownTask SelectedTask()
        {
            if (_taskList == null || _taskList.SelectedItems.Count == 0) return null;
            return _taskList.SelectedItems[0].Tag as ShutdownTask;
        }

        private static int IndexOfTask(ShutdownTask task)
        {
            if (task == null || _taskList == null) return -1;
            for (int i = 0; i < _taskList.Items.Count; i++)
            {
                if (ReferenceEquals(_taskList.Items[i].Tag, task)) return i;
            }
            return -1;
        }

        /// <summary>任务列表与磁盘不一致（数量或内容变化）时重建。</summary>
        private static bool TaskListStale()
        {
            if (_taskList == null) return false;
            List<ShutdownTask> tasks = TaskStore.Load();
            if (tasks.Count != _taskList.Items.Count) return true;
            DayState ds = DayState.LoadToday();
            for (int i = 0; i < tasks.Count; i++)
            {
                var tag = _taskList.Items[i].Tag as ShutdownTask;
                if (tag == null || tag.Dialog != tasks[i].Dialog || tag.Warn != tasks[i].Warn ||
                    tag.Shutdown != tasks[i].Shutdown || tag.Enabled != tasks[i].Enabled ||
                    tag.IsBuiltin != tasks[i].IsBuiltin) return true;
                // 行的“关机”列是否显示了 pass 延迟标记，也要跟 key 状态一致
                string shown = _taskList.Items[i].SubItems[3].Text;
                bool pass = ds.IsPassTask(tasks[i]) && tasks[i].Enabled;
                if (shown != Settings.TimeText(tasks[i].Shutdown) + (pass ? " → 22:45" : "")) return true;
                // 第一列状态文字（内置/启用/禁用）
                string stateShown = _taskList.Items[i].Text;
                if (stateShown != (tasks[i].IsBuiltin ? "内置" : (tasks[i].Enabled ? "启用" : "禁用"))) return true;
            }
            return false;
        }

        private static int FindTaskIndex(List<ShutdownTask> list, ShutdownTask t)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Dialog == t.Dialog && list[i].Warn == t.Warn && list[i].Shutdown == t.Shutdown) return i;
            }
            return -1;
        }

        private static void EditSelectedTask()
        {
            ShutdownTask selected = SelectedTask();
            if (selected == null) { MessageBox.Show("请先在列表中选择一个任务。", "定时关机", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (selected.IsBuiltin)
            {
                MessageBox.Show("内置常驻任务（22:30 提醒 · 22:35 消息 · 22:40 关机）的时间不可修改（pass 只对它生效，且不可删除）。\r\n\r\n可以用“启用/禁用”暂时关闭它，或添加自定义任务。", "编辑任务", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (var dlg = new TaskEditForm(selected))
            {
                if (dlg.ShowDialog() != DialogResult.OK) return;
                List<ShutdownTask> tasks = TaskStore.Load();
                int index = FindTaskIndex(tasks, selected);
                if (index < 0) { MessageBox.Show("该任务已不存在（可能已被其他窗口修改），已刷新列表。", "定时关机", MessageBoxButtons.OK, MessageBoxIcon.Information); UpdateTaskList(); return; }
                tasks[index] = dlg.Result;
                TaskStore.Save(tasks);
                AfterTasksChanged("已修改任务：" + selected.Text() + " → " + dlg.Result.Text());
            }
        }

        private static void ToggleSelectedTask()
        {
            ShutdownTask selected = SelectedTask();
            if (selected == null) { MessageBox.Show("请先在列表中选择一个任务。", "定时关机", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            List<ShutdownTask> tasks = TaskStore.Load();
            int index = FindTaskIndex(tasks, selected);
            if (index < 0) { UpdateTaskList(); return; }
            tasks[index].Enabled = !tasks[index].Enabled;
            TaskStore.Save(tasks);
            AfterTasksChanged("任务已" + (tasks[index].Enabled ? "启用" : "禁用") + "：" + tasks[index].Text());
        }

        private static void DeleteSelectedTask()
        {
            ShutdownTask selected = SelectedTask();
            if (selected == null) { MessageBox.Show("请先在列表中选择一个任务。", "定时关机", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (selected.IsBuiltin)
            {
                MessageBox.Show("内置常驻任务（22:30 提醒 · 22:35 消息 · 22:40 关机）不可删除。\r\n\r\n它可以被启用/禁用（时间不可改），但始终保留。", "删除任务", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<ShutdownTask> tasks = TaskStore.Load();
            int index = FindTaskIndex(tasks, selected);
            if (index < 0) { UpdateTaskList(); return; }
            if (tasks[index].IsBuiltin)
            {
                MessageBox.Show("内置常驻任务不可删除。", "删除任务", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (MessageBox.Show("确定删除这个任务吗？\r\n\r\n" + tasks[index].Text(), "删除任务", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            tasks.RemoveAt(index);
            TaskStore.Save(tasks);
            AfterTasksChanged("已删除任务：" + selected.Text());
        }

        private static void AddTask()
        {
            using (var dlg = new TaskEditForm(null))
            {
                if (dlg.ShowDialog() != DialogResult.OK) return;
                List<ShutdownTask> tasks = TaskStore.Load();
                for (int i = 0; i < tasks.Count; i++)
                {
                    if (tasks[i].Dialog == dlg.Result.Dialog && tasks[i].Warn == dlg.Result.Warn && tasks[i].Shutdown == dlg.Result.Shutdown)
                    {
                        if (MessageBox.Show("已存在相同时间的任务：\r\n\r\n" + tasks[i].Text() + "\r\n\r\n仍要添加吗？", "添加任务", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                            return;
                        break;
                    }
                }
                tasks.Add(dlg.Result);
                TaskStore.Save(tasks);
                AfterTasksChanged("已添加任务：" + dlg.Result.Text());
            }
        }

        private static void AfterTasksChanged(string log)
        {
            Logger.Info(log);
            UpdateTaskList();
            UpdateMenuAndTip();
            UpdateStatus();
        }

        private static void UpdateStatus()
        {
            if (_statusLabel == null) return;
            DateTime now = DateTime.Now;
            DayState ds = DayState.LoadToday();
            List<ShutdownTask> enabled = TaskStore.Enabled(TaskStore.Load());
            string next = "（无）";
            int best = int.MaxValue;
            var nextTask = (ShutdownTask)null;
            foreach (ShutdownTask t in enabled)
            {
                int minute = ds.IsPassTask(t) ? Settings.PassShutdownMinute : t.Shutdown;
                int m = Messaging.MinutesUntilShutdown(now, minute);
                if (m < best) { best = m; next = Settings.TimeText(minute); nextTask = t; }
            }
            string todayState;
            if (ds.Paused) todayState = "【已暂停全部任务】需 key 2c0s1h017666 恢复";
            else if (ds.SkipToday) todayState = "【已跳过当日计划】key continue 可解除";
            else if (ds.HasAnyPass) todayState = "【pass】" + DescribeTasks(ds.PassTasks) + " 延迟到 22:45";
            else todayState = "正常";
            string s = "当前时间 " + now.ToString("HH:mm:ss") + "    登录任务：" + (Tasks.Exists() ? "已创建（登录后 20 秒后台运行）" : "未创建，请重新打开本程序") + "\r\n" +
                "已启用任务：" + enabled.Count + " 个    下次关机：" + next + (best < int.MaxValue ? "（约 " + best + " 分钟后）" : "") +
                (nextTask != null ? "  " + (ds.IsPassTask(nextTask) ? "[pass 延迟]" : "") : "") + "    今日状态：" + todayState + "\r\n" +
                "（到关机时间立即关机；key pass 只对内置常驻任务（22:40 关机）生效）\r\n" +
                "任务文件：" + AppInfo.TasksFile + "（可在计划窗口中添加/编辑/删除任务）";
            if (!string.Equals(_statusLabel.Text, s, StringComparison.Ordinal)) _statusLabel.Text = s;
        }

        private static void UpdateLog()
        {
            if (_logBox == null) return;
            try
            {
                if (!File.Exists(AppInfo.LogFile)) return;
                string text;
                using (var fs = new FileStream(AppInfo.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    text = sr.ReadToEnd();
                }
                if (text.Length > 6000) text = text.Substring(text.Length - 6000);
                if (!string.Equals(_logBox.Text, text, StringComparison.Ordinal))
                {
                    _logBox.Text = text;
                    _logBox.SelectionStart = _logBox.TextLength;
                    _logBox.ScrollToCaret();
                }
            }
            catch { }
        }

        private static void UpdateMenuAndTip()
        {
            if (_host == null) return;
            List<ShutdownTask> enabled = TaskStore.Enabled(TaskStore.Load());
            var items = new List<string>();
            int i = 0;
            foreach (ShutdownTask t in enabled)
            {
                items.Add("● " + t.Text());
                i++;
                if (i >= 8) { items.Add("… 还有 " + (enabled.Count - 8) + " 个任务"); break; }
            }
            _host.SetMenuItems(items.ToArray());
            _host.SetTooltip(BuildTip());
        }

        private static string BuildTip()
        {
            List<ShutdownTask> enabled = TaskStore.Enabled(TaskStore.Load());
            if (enabled.Count == 0) return "定时关机：无启用任务";
            var sb = new StringBuilder("定时关机：");
            int i = 0;
            foreach (ShutdownTask t in enabled)
            {
                if (i > 0) sb.Append("；");
                sb.Append(Settings.TimeText(t.Shutdown));
                i++;
                if (i >= 4) { sb.Append(" …"); break; }
            }
            return sb.ToString();
        }

        private static void HandleMenuCommand(uint id)
        {
            if (id == _host.ExitMessage)
            {
                ShutdownController.AbortOwnPendingShutdown("退出托盘程序");
                ExitEvent.Set();
                _reallyClosing = true;
                if (_consoleForm != null) _consoleForm.Close();
                Native.PostMessage(_host.Hwnd, _host.ExitMessage, IntPtr.Zero, IntPtr.Zero);
                Native.PostQuitMessage(0);
                return;
            }
            if (id == _host.OpenPlanId) { ShowPlanWindow(); }
            else if (id == _host.ShowWindowId) { ShowPlanWindow(); }
            else if (id == _host.WarnNowId)
            {
                List<ShutdownTask> enabled = TaskStore.Enabled(TaskStore.Load());
                DateTime now = DateTime.Now;
                ShutdownTask next = null; int best = int.MaxValue;
                foreach (ShutdownTask t in enabled)
                {
                    int m = Messaging.MinutesUntilShutdown(now, t.Shutdown);
                    if (m < best) { best = m; next = t; }
                }
                if (next == null) { MessageBox.Show("没有启用的任务。", "定时关机", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                string message = Messaging.ComposeWarnMessage(best);
                Logger.Info("手动发送系统消息：" + message);
                foreach (int sid in Messaging.GetInteractiveSessions()) Messaging.Send(sid, "定时关机提醒", message, "手动");
                if (_host != null) _host.ShowBalloon("定时关机提醒", message);
            }
            else if (id >= _host.PlanItemBase && id < _host.PlanItemBase + 200)
            {
                int idx = (int)((id - _host.PlanItemBase) / 10);
                ShowPlanWindow();
                if (_taskList != null && idx >= 0 && idx < _taskList.Items.Count)
                {
                    _taskList.Items[idx].Selected = true;
                    _taskList.Focus();
                }
            }
            else if (id == _host.RemoveAllId)
            {
                if (MessageBox.Show("卸载将退出托盘提醒、取消挂起的关机，并删除登录任务：" + Tasks.TaskName + "。\r\n\r\n卸载后将不再自动提醒和关机，确定吗？",
                        "卸载定时关机", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                {
                    Tasks.Delete();
                    ShutdownController.CancelAllPending("卸载");
                    Logger.Info("用户卸载了定时关机。");
                    ExitEvent.Set();
                    _reallyClosing = true;
                    if (_consoleForm != null) _consoleForm.Close();
                    if (_host != null) Native.PostMessage(_host.Hwnd, _host.ExitMessage, IntPtr.Zero, IntPtr.Zero);
                }
            }
        }

        private static void OpenLog()
        {
            try
            {
                if (File.Exists(AppInfo.LogFile))
                    Process.Start(new ProcessStartInfo("notepad.exe", "\"" + AppInfo.LogFile + "\"") { UseShellExecute = true });
                else
                    MessageBox.Show("暂无日志：" + AppInfo.LogFile, "定时关机", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Logger.Error("打开日志失败：" + ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ 任务编辑对话框

    internal sealed class TaskEditForm : Form
    {
        private readonly DateTimePicker _dialogPicker, _warnPicker, _shutdownPicker;
        private readonly CheckBox _enabledBox;
        public ShutdownTask Result { get; private set; }

        public TaskEditForm(ShutdownTask existing)
        {
            Text = existing == null ? "添加关机任务" : "编辑关机任务";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(440, 280);
            Font = new Font("Microsoft YaHei UI", 10F);

            int d = existing == null ? Settings.DefaultDialogMinute : existing.Dialog;
            int w = existing == null ? Settings.DefaultWarnMinute : existing.Warn;
            int s = existing == null ? Settings.DefaultShutdownMinute : existing.Shutdown;

            // 三个时间选择框分别对应三行（提醒窗口 / 系统消息 / 关机），y 坐标各不相同
            _dialogPicker = MakePicker(d, 22);
            _warnPicker = MakePicker(w, 62);
            _shutdownPicker = MakePicker(s, 102);

            Controls.Add(new Label { Text = "提醒窗口时间：", Location = new Point(24, 26), AutoSize = true });
            Controls.Add(_dialogPicker);
            Controls.Add(new Label { Text = "系统消息时间：", Location = new Point(24, 66), AutoSize = true });
            Controls.Add(_warnPicker);
            Controls.Add(new Label { Text = "关机时间：", Location = new Point(24, 106), AutoSize = true });
            Controls.Add(_shutdownPicker);
            _enabledBox = new CheckBox { Text = "启用此任务", Checked = existing == null || existing.Enabled, Location = new Point(180, 146), AutoSize = true };
            Controls.Add(_enabledBox);
            Controls.Add(new Label
            {
                Text = "每天按上述时间执行：提醒窗口（仅桌面会话）→ 系统消息 → 关闭电脑（到点立即关机）。",
                Location = new Point(24, 184),
                Size = new Size(400, 44),
                ForeColor = Color.Gray
            });

            var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Location = new Point(244, 238), Size = new Size(80, 30) };
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Location = new Point(334, 238), Size = new Size(80, 30) };
            ok.Click += (s2, e) =>
            {
                int dd = _dialogPicker.Value.Hour * 60 + _dialogPicker.Value.Minute;
                int ww = _warnPicker.Value.Hour * 60 + _warnPicker.Value.Minute;
                int ss = _shutdownPicker.Value.Hour * 60 + _shutdownPicker.Value.Minute;
                if (ss <= ww)
                {
                    MessageBox.Show("关机时间应晚于系统消息时间。", "时间设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    DialogResult = DialogResult.None;
                    return;
                }
                if (dd > ww)
                {
                    MessageBox.Show("提醒窗口时间不应晚于系统消息时间。", "时间设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    DialogResult = DialogResult.None;
                    return;
                }
                Result = new ShutdownTask(dd, ww, ss, _enabledBox.Checked);
            };
            Controls.Add(ok);
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;
        }

        private static DateTimePicker MakePicker(int minute, int y)
        {
            return new DateTimePicker
            {
                Format = DateTimePickerFormat.Custom,
                CustomFormat = "HH:mm",
                ShowUpDown = true,
                Location = new Point(180, y),
                Width = 90,
                Value = DateTime.Today.AddMinutes(((minute % 1440) + 1440) % 1440)
            };
        }
    }
}
