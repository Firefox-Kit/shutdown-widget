// ShutdownWidget.cs
// Windows 11 desktop widget: a clock that shuts down the PC at the times you set and shows an alert popup shortly before.
// Examples below use a shutdown at 22:00 with the alert 10 minutes before (21:50).
// All on-screen text (UI) is in English.
//
// Build: run build.cmd in this folder (uses the .NET Framework 4.x C# compiler that ships with Windows).
// The compiler built into Windows supports C# 5 only, so this file uses C# 5 syntax only.
//
// How it works
//   - There is one list of schedules (schedules.ini). A schedule runs once, on one day (one time), or every week on its days (repeat).
//   - A schedule that is turned on has two tasks in Windows Task Scheduler:
//       ShutdownWidget_Sched_<SID>_<id>     : runs shutdown.exe at 22:00
//       ShutdownWidget_SchedWarn_<SID>_<id> : runs "ShutdownWidget.exe --warn-schedule <id>" at 21:50 (alert popup)
//     Task Scheduler runs them, so the schedule survives closing the widget or restarting the PC.
//   - Where Task Scheduler cannot be used (company policy, etc.), the widget shows the alert and runs the shutdown
//     itself (the widget must keep running). The shutdown.exe /t timer is not used because it always forces (/f).
//   - At start and every 5 minutes the widget compares all its tasks with what it shows (time, days, turned on, skipped day).
//     It registers tasks that differ again and removes leftover ones. Only the shutdown task of a one-time shutdown that was
//     deleted or turned off in Task Scheduler counts as canceled.
//   - If a shutdown is set for a day that already has one, nothing is decided automatically: a popup asks which one to use.
//     The other one gives way: a one-time shutdown is turned off, a recurring schedule skips that day or loses the shared days.
//     If their times differ, both can be used, too. The widget also asks if it finds two shutdowns for the same time when it starts.
//     Canceling in the alert stops everything that is set for that time.
//   - When a one-time shutdown is over, it is turned off and stays in the list, like an alarm on a phone.
//   - A shutdown counts as canceled only when Windows confirms that its task is gone. Otherwise the widget keeps showing it.
//   - Closing the widget while any shutdown is active asks first and says what happens to each of them. The question comes from
//     the file, so it appears even if Task Scheduler hangs. It is left out only when Windows itself shuts down or restarts.
//
// Widget features
//   - A clock. Click it to switch to the time left until the next shutdown and back (the choice is saved)
//   - The button below it shows today's shutdowns and opens the list of all schedules: add, edit, turn on or off, skip today, delete
//   - Title bar buttons: ⋯ options menu, – minimize to tray (double-click the tray icon to show it again)
//   - Size: drag the widget's edges or corners (aspect ratio kept, 80% to 200%)
//   - Never leaves the screen (work area). Default position: bottom-left of the primary monitor
//
// Dependencies: no external libraries. Uses only .NET Framework 4.x (System, System.Drawing, System.Windows.Forms),
//               built-in Windows programs (schtasks.exe, shutdown.exe) and Win32 APIs (user32, dwmapi, kernel32).

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Media;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Shutdown Widget")]
[assembly: AssemblyProduct("ShutdownWidget")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace ShutdownWidget
{
    // ───────────────────────── Source settings (the shutdown time is set in the widget, not here) ─────────────────────────
    static class Config
    {
        // Force-close apps?
        //   false : normal shutdown. If a document is unsaved, Windows may stop the shutdown and wait for the user.
        //   true  : also closes programs with unsaved work, then shuts down (/f).
        public const bool ForceCloseApps = false;

        // shutdown.exe arguments used at the shutdown time
        public static string ShutdownArguments
        {
            get { return ForceCloseApps ? "/s /f /t 0" : "/s /t 0"; }
        }
    }

    // ───────────────────────── Entry point ─────────────────────────
    static class Program
    {
        public const string AppTitle = "Shutdown Widget";
        const string InstanceName = "Local\\ShutdownWidget.SingleInstance";
        const string ShowSignalName = "Local\\ShutdownWidget.Show";
        const string ShownSignalName = "Local\\ShutdownWidget.Shown";

        [STAThread]
        static void Main(string[] args)
        {
            Native.EnableDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args.Length > 0 && string.Equals(args[0], "--warn-schedule", StringComparison.OrdinalIgnoreCase))
            {
                RunScheduleWarning(args.Length > 1 ? args[1] : null);
                return;
            }

            Mutex mutex = null;
            try
            {
                bool createdNew;
                mutex = new Mutex(true, InstanceName, out createdNew);
                if (!createdNew)
                {
                    mutex.Dispose();
                    // Already running (including minimized to the tray): just signal that widget to show itself
                    if (!SignalRunningInstance())
                        MessageBox.Show("Shutdown Widget is already running.", AppTitle,
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
            }
            catch (Exception)
            {
                mutex = null;
            }

            EventWaitHandle showSignal = null, shownSignal = null;
            try { showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName); }
            catch (Exception) { showSignal = null; }
            try { shownSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShownSignalName); }
            catch (Exception) { shownSignal = null; }

            Log.Write("widget started, version " + Application.ProductVersion);
            try
            {
                Application.Run(new WidgetForm(showSignal, shownSignal));
            }
            finally
            {
                Log.Write("widget exited");
                if (showSignal != null) showSignal.Dispose();
                if (shownSignal != null) shownSignal.Dispose();
                if (mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch (Exception) { }
                    mutex.Dispose();
                }
            }
        }

        // Signals the running widget to show itself and waits briefly until it comes to the front.
        // Windows lets only this process (which the user just launched) bring a window to the front,
        // so hand that right to the running widget before signaling. (Otherwise it cannot come to the front.)
        static bool SignalRunningInstance()
        {
            EventWaitHandle show;
            try { show = EventWaitHandle.OpenExisting(ShowSignalName); }
            catch (Exception) { return false; }

            using (show)
            {
                EventWaitHandle shown = null;
                try { shown = EventWaitHandle.OpenExisting(ShownSignalName); }
                catch (Exception) { shown = null; }
                try
                {
                    Native.AllowAnyForeground();
                    if (shown != null) shown.Reset();
                    show.Set();
                    if (shown != null) shown.WaitOne(3000); // keep this process alive until the widget is shown
                }
                catch (Exception) { }
                finally
                {
                    if (shown != null) shown.Dispose();
                }
            }
            return true;
        }

        // When Task Scheduler runs "ShutdownWidget.exe --warn-schedule <id>" at the alert time
        static void RunScheduleWarning(string scheduleId)
        {
            ShutdownSchedule s;
            bool readOk = ScheduleStore.TryFindById(scheduleId, out s);
            for (int i = 0; !readOk && i < 20; i++) // in use by another program (backup, antivirus): wait up to about 10 seconds
            {
                Thread.Sleep(300);
                readOk = ScheduleStore.TryFindById(scheduleId, out s);
            }
            if (s == null || !s.Enabled || !s.AlertEnabled)
            {
                Log.Write("--warn-schedule " + scheduleId + ": " + (readOk ? "schedule missing or disabled" : "could not read the file") + ", skipped");
                return;
            }

            DateTime now = DateTime.Now;
            DateTime target;
            if (!Scheduler.TryGetActiveOrUpcomingOccurrence(s, now, out target))
            {
                Log.Write("--warn-schedule " + scheduleId + ": no upcoming occurrence, skipped");
                return;
            }

            TimeSpan left = target - now;
            if (left <= TimeSpan.Zero || left > TimeSpan.FromMinutes(s.LeadMinutes + 2))
            {
                Log.Write("--warn-schedule " + scheduleId + ": outside alert window, skipped");
                return;
            }
            if (!WarnMarker.TryClaim(target))
            {
                Log.Write("--warn-schedule " + scheduleId + ": alert already shown, skipped");
                return;
            }
            Log.Write("--warn-schedule " + scheduleId + " (" + Ui.Stamp(target) + "): showing alert");
            Application.Run(new WarningForm(target, s));
        }
    }

    // ───────────────────────── Schedule state (shared by the widget and the alert process) ─────────────────────────
    static class AppPaths
    {
        static readonly string dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShutdownWidget");

        public static string DataDir { get { return dataDir; } }

        public struct FileStamp
        {
            public readonly bool Exists;
            public readonly long WriteTicks;
            public readonly long Length;

            public FileStamp(bool exists, long writeTicks, long length)
            {
                Exists = exists;
                WriteTicks = writeTicks;
                Length = length;
            }

            public bool SameAs(FileStamp other)
            {
                return Exists == other.Exists && WriteTicks == other.WriteTicks && Length == other.Length;
            }
        }

        public static FileStamp ReadFileStamp(string path)
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists) return new FileStamp(false, 0L, 0L);
                return new FileStamp(true, fi.LastWriteTimeUtc.Ticks, fi.Length);
            }
            catch (Exception)
            {
                return new FileStamp(false, -1L, -1L);
            }
        }

        // Reads a text file without getting in the way of the other process (widget or alert) that may be saving it
        public static List<string> ReadLines(string path)
        {
            List<string> lines = new List<string>();
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader reader = new StreamReader(fs, Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null) lines.Add(line);
            }
            return lines;
        }

        // Saves a text file in one step: writes a temporary file, then swaps it in. Readers see the old or the new
        // content, never a part of it, and a power cut cannot leave an empty file. Throws if it cannot be saved.
        public static void WriteFile(string path, string text, Encoding encoding)
        {
            Directory.CreateDirectory(DataDir);
            string temp = path + "." + Process.GetCurrentProcess().Id + ".tmp";
            try
            {
                using (FileStream fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = encoding.GetBytes(text);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                for (int attempt = 0; ; attempt++)
                {
                    int error;
                    if (Native.MoveOver(temp, path, out error)) return;
                    if (attempt >= 5) throw new IOException(new Win32Exception(error).Message);
                    Thread.Sleep(50); // briefly in use (antivirus scan, the other process)
                }
            }
            finally
            {
                try { File.Delete(temp); } catch (Exception) { }
            }
        }
    }

    // Who runs a shutdown, as saved in the schedule file
    static class RunMode
    {
        public const string Task = "task";
        public const string TaskWithoutAlert = "task-noalert";
        public const string Widget = "fallback";

        public static string Of(bool usesTaskScheduler, bool alertTaskFailed)
        {
            return !usesTaskScheduler ? Widget : alertTaskFailed ? TaskWithoutAlert : Task;
        }
    }

    // ───────────────────────── Schedules (%LOCALAPPDATA%\ShutdownWidget\schedules.ini) ─────────────────────────
    sealed class ShutdownSchedule
    {
        public const int MaskEveryDay = 0x7F;   // Sun..Sat
        public const int MaskWeekdays = 0x3E;   // Mon..Fri (bits 1..5)
        public const int MaskWeekends = 0x41;   // Sun + Sat (bits 0, 6)

        public string Id = "";
        public bool Enabled = true;
        public DateTime Date = DateTime.MinValue; // the day on which it runs once. MinValue = it repeats on the days in DaysMask
        public int ShutdownMinutes = 22 * 60;
        public int DaysMask = MaskEveryDay;
        public bool AlertEnabled = true;
        public int AlertMinutes = 21 * 60 + 50;
        public bool UsesTaskScheduler = true;
        public bool AlertTaskFailed; // Windows runs the shutdown but refused its alert task: only the running widget shows the alert
        public DateTime[] SkipDates = NoDates; // days on which it does not run, e.g. canceled for today

        static readonly DateTime[] NoDates = new DateTime[0];

        public string Mode
        {
            get { return RunMode.Of(UsesTaskScheduler, AlertTaskFailed); }
        }

        public bool IsOneTime
        {
            get { return Date != DateTime.MinValue; }
        }

        // When it runs once
        public DateTime Target
        {
            get { return Date.AddMinutes(ShutdownMinutes); }
            set { Date = value.Date; ShutdownMinutes = (int)value.TimeOfDay.TotalMinutes; }
        }

        // The days on which it repeats (0 = it is turned off or runs once)
        public int ActiveDays
        {
            get { return Enabled && !IsOneTime ? DaysMask : 0; }
        }

        // The days on which both shut down the PC every week, at the same time or at different times
        public int SharedDays(ShutdownSchedule o)
        {
            return ActiveDays & o.ActiveDays;
        }

        public bool SameTime(ShutdownSchedule o)
        {
            return ShutdownMinutes == o.ShutdownMinutes;
        }

        // It gives way to another shutdown on these days. Without any day left, it is turned off (and keeps its days for later).
        public void RemoveDays(int days)
        {
            if ((DaysMask & ~days) != 0) DaysMask &= ~days;
            else Enabled = false;
        }

        public int LeadMinutes
        {
            get { return ((ShutdownMinutes - AlertMinutes) % 1440 + 1440) % 1440; }
        }

        // Schedules in the list are never changed in place: change a copy, then apply it (Scheduler.ApplySchedule)
        public ShutdownSchedule Clone()
        {
            return (ShutdownSchedule)MemberwiseClone();
        }

        // Whether it shuts down at this time (not turned off, skipped or changed)
        public bool RunsAt(DateTime target)
        {
            return Covers(target) && !IsSkipped(target);
        }

        // Its run on this day (MinValue = it does not run then: turned off, skipped or not its day)
        public DateTime RunOn(DateTime day)
        {
            DateTime run = day.Date.AddMinutes(ShutdownMinutes);
            return RunsAt(run) ? run : DateTime.MinValue;
        }

        // Whether it is turned on and set for this time and day, no matter if this run is skipped
        public bool Covers(DateTime target)
        {
            if (IsOneTime) return Enabled && target == Target;
            return target.TimeOfDay == TimeSpan.FromMinutes(ShutdownMinutes) && (ActiveDays & (1 << (int)target.DayOfWeek)) != 0;
        }

        public bool IsSkipped(DateTime day)
        {
            return Array.IndexOf(SkipDates, day.Date) >= 0;
        }

        // Any number of days can be skipped: today, and days for which another shutdown was chosen
        public void Skip(DateTime day)
        {
            List<DateTime> days = new List<DateTime>(SkipDates);
            days.RemoveAll(delegate(DateTime d) { return d < DateTime.Today || d == day.Date; });
            days.Add(day.Date);
            days.Sort();
            SkipDates = days.ToArray();
        }

        public void ClearSkip(DateTime day)
        {
            SkipDates = Array.FindAll(SkipDates, delegate(DateTime d) { return d != day.Date; });
        }

        public void ClearAllSkips()
        {
            SkipDates = NoDates;
        }

        public string FormatSkipDates()
        {
            return string.Join(",", Array.ConvertAll(SkipDates, delegate(DateTime d) { return d.ToString(DateFormat, CultureInfo.InvariantCulture); }));
        }

        public void ParseSkipDates(string text)
        {
            List<DateTime> days = new List<DateTime>();
            foreach (string part in text.Split(','))
            {
                DateTime day;
                if (DateTime.TryParseExact(part.Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) days.Add(day);
            }
            SkipDates = days.ToArray();
        }

        const string DateFormat = "yyyy-MM-dd";

        public static string NewId()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        static readonly string[] DayNames = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        static readonly int[] DayOrder = { 1, 2, 3, 4, 5, 6, 0 };

        // "Every day", "Mon, Tue" or, if it runs once, "Wed, Dec 23"
        public string FormatDays()
        {
            return IsOneTime ? Ui.DateLabel(Date) : FormatDays(DaysMask);
        }

        public static string FormatDays(int mask)
        {
            if (mask == MaskEveryDay) return "Every day";
            if (mask == MaskWeekdays) return "Weekdays";
            if (mask == MaskWeekends) return "Weekends";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 7; i++)
            {
                int d = DayOrder[i];
                if ((mask & (1 << d)) != 0)
                {
                    if (sb.Length > 0) sb.Append(", ");
                    sb.Append(DayNames[d]);
                }
            }
            return sb.Length > 0 ? sb.ToString() : "No days";
        }

        // For use in a sentence: "every day", "on weekdays", "on Mon, Tue"
        public static string OnDays(int mask)
        {
            if (mask == MaskEveryDay) return "every day";
            string days = FormatDays(mask);
            return "on " + (mask == MaskWeekdays || mask == MaskWeekends ? days.ToLowerInvariant() : days);
        }

        // "Every day at 21:00, alert 10 min before" or "Today at 22:00, no alert"
        public string Describe()
        {
            return (IsOneTime ? Ui.Capital(Ui.When(Target, DateTime.Now)) : FormatDays() + " at " + WidgetSettings.FormatClock(ShutdownMinutes)) +
                   ", " + Ui.AlertText(AlertEnabled ? LeadMinutes : 0);
        }

        public bool SameAs(ShutdownSchedule o)
        {
            if (o == null) return false;
            return string.Equals(Id, o.Id, StringComparison.OrdinalIgnoreCase) &&
                   Enabled == o.Enabled &&
                   Date == o.Date &&
                   ShutdownMinutes == o.ShutdownMinutes &&
                   DaysMask == o.DaysMask &&
                   AlertEnabled == o.AlertEnabled &&
                   AlertMinutes == o.AlertMinutes &&
                   Mode == o.Mode &&
                   FormatSkipDates() == o.FormatSkipDates();
        }
    }

    static class ScheduleStore
    {
        static readonly string FilePath = Path.Combine(AppPaths.DataDir, "schedules.ini");

        const string OneTimeFormat = "yyyy-MM-dd'T'HH:mm"; // in place of the time: it runs once, on this day

        public const string UnreadableNote = "\n\nThe schedule file cannot be read right now, so there may be another shutdown that stays active.";

        public static AppPaths.FileStamp GetFileStamp()
        {
            return AppPaths.ReadFileStamp(FilePath);
        }

        // Reads all schedules. If there is no file: true with an empty list.
        // false if it cannot be read right now: callers must not treat that as "there are no schedules".
        public static bool TryLoad(out List<ShutdownSchedule> list)
        {
            for (int attempt = 0; ; attempt++)
            {
                list = new List<ShutdownSchedule>();
                try
                {
                    if (File.Exists(FilePath)) Parse(AppPaths.ReadLines(FilePath), list);
                    list.Sort(ByTime);
                    return true;
                }
                catch (Exception)
                {
                    if (attempt >= 2) return false;
                    Thread.Sleep(100);
                }
            }
        }

        static void Parse(List<string> lines, List<ShutdownSchedule> list)
        {
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] p = line.Split('|');
                if (p.Length < 6) continue;
                int shutMin, days, alertMin;
                DateTime once;
                bool isOnce = DateTime.TryParseExact(p[2].Trim(), OneTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out once);
                if (isOnce) shutMin = (int)once.TimeOfDay.TotalMinutes;
                else if (!WidgetSettings.TryParseClock(p[2], out shutMin)) continue;
                if (!int.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out days)) continue;
                if (!WidgetSettings.TryParseClock(p[5], out alertMin)) alertMin = ((shutMin - 10) % 1440 + 1440) % 1440;
                ShutdownSchedule s = new ShutdownSchedule();
                if (isOnce) s.Date = once.Date;
                s.Id = p[0].Trim();
                if (s.Id.Length == 0) s.Id = ShutdownSchedule.NewId();
                s.Enabled = p[1].Trim() == "1";
                s.ShutdownMinutes = shutMin;
                s.DaysMask = days & 0x7F;
                if (s.DaysMask == 0) s.DaysMask = ShutdownSchedule.MaskEveryDay;
                s.AlertEnabled = p[4].Trim() == "1";
                s.AlertMinutes = alertMin;
                string mode = p.Length < 7 ? RunMode.Task : p[6].Trim();
                s.UsesTaskScheduler = mode != RunMode.Widget;
                s.AlertTaskFailed = mode == RunMode.TaskWithoutAlert;
                if (p.Length >= 8) s.ParseSkipDates(p[7]);
                list.Add(s);
            }
        }

        public static bool Save(List<ShutdownSchedule> list, out string error)
        {
            error = null;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                ShutdownSchedule s = list[i];
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}\r\n",
                    s.Id,
                    s.Enabled ? 1 : 0,
                    s.IsOneTime ? s.Target.ToString(OneTimeFormat, CultureInfo.InvariantCulture) : WidgetSettings.FormatClock(s.ShutdownMinutes),
                    s.IsOneTime ? 0 : s.DaysMask,
                    s.AlertEnabled ? 1 : 0,
                    WidgetSettings.FormatClock(s.AlertMinutes),
                    s.Mode,
                    s.FormatSkipDates());
            }
            try
            {
                AppPaths.WriteFile(FilePath, sb.ToString(), Encoding.UTF8);
                return true;
            }
            catch (Exception ex)
            {
                error = "The schedule file could not be saved: " + ex.Message;
                Log.Write(error);
                return false;
            }
        }

        public static ShutdownSchedule Find(List<ShutdownSchedule> list, string id)
        {
            for (int i = 0; i < list.Count; i++)
                if (string.Equals(list[i].Id, id, StringComparison.OrdinalIgnoreCase)) return list[i];
            return null;
        }

        // Reads one schedule from the file (s = null: there is none). false if the file cannot be read right now.
        public static bool TryFindById(string id, out ShutdownSchedule s)
        {
            List<ShutdownSchedule> all;
            bool ok = TryLoad(out all);
            s = ok ? Find(all, id) : null;
            return ok;
        }

        public static string Modes(List<ShutdownSchedule> list)
        {
            return string.Join(",", list.ConvertAll(delegate(ShutdownSchedule s) { return s.Mode; }).ToArray());
        }

        // The order of the cards: by time, one-time shutdowns before recurring ones for the same time
        public static int ByTime(ShutdownSchedule a, ShutdownSchedule b)
        {
            int cmp = a.ShutdownMinutes.CompareTo(b.ShutdownMinutes);
            if (cmp == 0) cmp = b.IsOneTime.CompareTo(a.IsOneTime);
            if (cmp == 0) cmp = a.Date.CompareTo(b.Date);
            return cmp != 0 ? cmp : string.Compare(a.Id, b.Id, StringComparison.Ordinal);
        }

        public static bool SameList(List<ShutdownSchedule> a, List<ShutdownSchedule> b)
        {
            if (a == null || b == null) return a == b;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!a[i].SameAs(b[i])) return false;
            return true;
        }
    }

    // ───────────────────────── Duplicate alert guard ─────────────────────────
    // Whichever shows the alert first (the alert task or the widget) records the shutdown time, so the same alert never appears twice.
    // One line per shutdown time: several alerts can be due at once, so remembering only the last one would show them again and again.
    static class WarnMarker
    {
        const string MutexName = "Local\\ShutdownWidget.Warn";

        // Times this process already knows to be claimed, so that asking every second does not touch the file again
        static readonly List<string> known = new List<string>();

        static string FilePath
        {
            get { return Path.Combine(AppPaths.DataDir, "warned.txt"); }
        }

        // If nobody has shown the alert for this shutdown time yet, record it and return true.
        // Also true when it cannot be checked: an alert shown twice is better than no alert.
        public static bool TryClaim(DateTime target)
        {
            string stamp = Ui.Stamp(target);
            if (known.Contains(stamp)) return false;
            known.Add(stamp);
            bool first = true;
            Update(delegate(List<string> stamps)
            {
                first = !stamps.Contains(stamp);
                if (first) stamps.Add(stamp);
                return first;
            });
            return first;
        }

        // Whether the alert for this shutdown time has already appeared
        public static bool WasShown(DateTime target)
        {
            string stamp = Ui.Stamp(target);
            if (known.Contains(stamp)) return true;
            try { return File.Exists(FilePath) && AppPaths.ReadLines(FilePath).Contains(stamp); }
            catch (Exception) { return false; }
        }

        // Forgets one shutdown time, so that scheduling the same time again shows its alert again
        public static void Clear(DateTime target)
        {
            string stamp = Ui.Stamp(target);
            known.Remove(stamp);
            Update(delegate(List<string> stamps) { return stamps.Remove(stamp); });
        }

        // Runs change on the recorded times and saves them if it returns true
        static void Update(Predicate<List<string>> change)
        {
            Mutex m = null;
            bool owned = false;
            try
            {
                m = new Mutex(false, MutexName);
                try { owned = m.WaitOne(3000); }
                catch (AbandonedMutexException) { owned = true; }

                List<string> stamps = File.Exists(FilePath) ? AppPaths.ReadLines(FilePath) : new List<string>();
                stamps.RemoveAll(delegate(string s)
                {
                    DateTime t;
                    return !Ui.TryParseStamp(s, out t) || t < DateTime.Now.AddDays(-1);
                });
                if (change(stamps)) AppPaths.WriteFile(FilePath, string.Join("\r\n", stamps.ToArray()), Encoding.ASCII);
            }
            catch (Exception ex)
            {
                Log.Write("could not update the record of shown alerts: " + ex.Message);
            }
            finally
            {
                if (m != null)
                {
                    if (owned)
                    {
                        try { m.ReleaseMutex(); } catch (Exception) { }
                    }
                    m.Dispose();
                }
            }
        }
    }

    // ───────────────────────── Activity log (%LOCALAPPDATA%\ShutdownWidget\log.txt) ─────────────────────────
    static class Log
    {
        const long MaxBytes = 256 * 1024;
        static readonly object Sync = new object();
        static readonly int Pid = Process.GetCurrentProcess().Id;

        static string FilePath
        {
            get { return Path.Combine(AppPaths.DataDir, "log.txt"); }
        }

        public static void Write(string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) +
                          " [" + Pid + "] " + message + "\r\n";
            lock (Sync)
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        Directory.CreateDirectory(AppPaths.DataDir);
                        FileInfo info = new FileInfo(FilePath);
                        if (info.Exists && info.Length > MaxBytes)
                        {
                            string old = Path.Combine(AppPaths.DataDir, "log.old.txt");
                            if (File.Exists(old)) File.Delete(old);
                            File.Move(FilePath, old);
                        }
                        File.AppendAllText(FilePath, line, Encoding.UTF8);
                        return;
                    }
                    catch (Exception)
                    {
                        Thread.Sleep(30); // in case the alert process writes at the same time
                    }
                }
            }
        }
    }

    // ───────────────────────── Schedule/cancel (Task Scheduler + shutdown.exe) ─────────────────────────
    static class Scheduler
    {
        static readonly string UserTag = GetUserTag();

        // When a one-time shutdown whose day is over runs: the next time the clock shows its time (timeOfDay = time after midnight),
        // skipping one that is 1 minute away or less (its task might not be registered in time). Usually today or
        // tomorrow; only for 00:00 between 23:59 and midnight is it the day after tomorrow.
        public static DateTime NextTarget(DateTime now, TimeSpan timeOfDay)
        {
            DateTime target = now.Date + timeOfDay;
            while (!IsAhead(target, now)) target = target.AddDays(1);
            return target;
        }

        // Whether there is enough time left to set a shutdown for this time
        public static bool IsAhead(DateTime target, DateTime now)
        {
            return target - now > TimeSpan.FromMinutes(1);
        }

        // Whether the alert is due now or within 5 seconds. Its task could then be registered too late (Task Scheduler does not
        // start a task whose time was already over), so the widget shows such an alert at once.
        public static bool AlertIsDue(DateTime warnAt)
        {
            return warnAt <= DateTime.Now.AddSeconds(5);
        }

        // Called by the widget at the shutdown time in fallback mode
        public static void ShutdownNow()
        {
            string output;
            int code = Run(SystemExe("shutdown.exe"), Config.ShutdownArguments, out output);
            if (code != 0) Log.Write("shutdown.exe failed (" + code + "): " + output);
        }

        // Gets the task state (last run time and result, next run time) for the log
        public static string DescribeTask(string name)
        {
            string output;
            int code = Run(SystemExe("schtasks.exe"), "/query /tn \"" + name + "\" /v /fo list", out output);
            return code == 0 ? output : "query failed (" + code + "): " + output;
        }

        // true = exists, false = does not exist, null = could not check (e.g. the Task Scheduler service does not answer)
        public static bool? TaskExists(string name)
        {
            string output;
            int code = Run(SystemExe("schtasks.exe"), "/query /tn \"" + name + "\" /hresult", out output);
            if (code == 0) return true;
            if (code == TaskNotFound) return false;
            return null;
        }

        // true = the task is gone (also if there was none), false = it is still there or that could not be checked
        static bool DeleteTask(string name)
        {
            string output;
            int code = Run(SystemExe("schtasks.exe"), "/delete /tn \"" + name + "\" /f /hresult", out output);
            if (code == 0 || code == TaskNotFound) return true;
            Log.Write("could not delete the task " + name + " (" + code + "): " + output);
            return code != TimedOut && TaskExists(name) == false;
        }

        // An alert may stay open until the shutdown. Task Scheduler closes it after this many minutes, so allow some more.
        static int AlertTimeLimit(int leadMinutes)
        {
            return leadMinutes + 60;
        }

        // An existing task of this name is replaced
        static bool CreateTask(string name, TaskPlan plan, string command, string arguments,
            string description, int timeLimitMinutes, bool startWhenAvailable, out string error)
        {
            error = null;
            string xmlPath = Path.Combine(AppPaths.DataDir, "task-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                // schtasks /xml expects UTF-16 XML, so save as Encoding.Unicode (with BOM)
                File.WriteAllText(xmlPath,
                    BuildTaskXml(plan, command, arguments, description, timeLimitMinutes, startWhenAvailable),
                    Encoding.Unicode);
                string output;
                int code = Run(SystemExe("schtasks.exe"),
                    "/create /tn \"" + name + "\" /xml \"" + xmlPath + "\" /f", out output);
                if (code != 0)
                {
                    error = output.Length > 0 ? output : "exit code " + code;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                try { File.Delete(xmlPath); } catch (Exception) { }
            }
        }

        static readonly string[] XmlDays = { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };

        // A minute before the skipped run, so there is no doubt that it is left out
        static DateTime EndOf(Period p)
        {
            return p.Until.AddMinutes(-1);
        }

        static string BuildTaskXml(TaskPlan plan, string command, string arguments, string description,
            int timeLimitMinutes, bool startWhenAvailable)
        {
            string sid = null;
            try
            {
                SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
                if (user != null) sid = user.Value;
            }
            catch (Exception) { }

            StringBuilder x = new StringBuilder();
            x.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
            x.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
            x.AppendLine("  <RegistrationInfo>");
            x.AppendLine("    <Description>" + Esc(description) + "</Description>");
            x.AppendLine("  </RegistrationInfo>");
            x.AppendLine("  <Triggers>");
            if (plan.Days == 0) x.AppendLine("    <TimeTrigger><StartBoundary>" + Ui.Stamp(plan.Once) + "</StartBoundary><Enabled>true</Enabled></TimeTrigger>");
            foreach (Period p in plan.Weekly)
            {
                x.AppendLine("    <CalendarTrigger>");
                x.AppendLine("      <StartBoundary>" + Ui.Stamp(p.From) + "</StartBoundary>");
                if (p.Until != DateTime.MaxValue) x.AppendLine("      <EndBoundary>" + Ui.Stamp(EndOf(p)) + "</EndBoundary>");
                x.AppendLine("      <Enabled>true</Enabled>");
                x.AppendLine("      <ScheduleByWeek>");
                x.AppendLine("        <DaysOfWeek>");
                for (int d = 0; d < 7; d++)
                    if ((plan.Days & (1 << d)) != 0) x.AppendLine("          <" + XmlDays[d] + " />");
                x.AppendLine("        </DaysOfWeek>");
                x.AppendLine("        <WeeksInterval>1</WeeksInterval>");
                x.AppendLine("      </ScheduleByWeek>");
                x.AppendLine("    </CalendarTrigger>");
            }
            x.AppendLine("  </Triggers>");
            x.AppendLine("  <Principals>");
            x.AppendLine("    <Principal id=\"Author\">");
            if (sid != null) x.AppendLine("      <UserId>" + Esc(sid) + "</UserId>");
            x.AppendLine("      <LogonType>InteractiveToken</LogonType>");
            x.AppendLine("      <RunLevel>LeastPrivilege</RunLevel>");
            x.AppendLine("    </Principal>");
            x.AppendLine("  </Principals>");
            x.AppendLine("  <Settings>");
            x.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
            x.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
            x.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
            // Whether to run later if the scheduled time was missed (sleep, etc.)
            x.AppendLine("    <StartWhenAvailable>" + (startWhenAvailable ? "true" : "false") + "</StartWhenAvailable>");
            x.AppendLine("    <Enabled>true</Enabled>");
            x.AppendLine("    <WakeToRun>false</WakeToRun>");
            x.AppendLine("    <ExecutionTimeLimit>PT" + timeLimitMinutes + "M</ExecutionTimeLimit>");
            x.AppendLine("  </Settings>");
            x.AppendLine("  <Actions Context=\"Author\">");
            x.AppendLine("    <Exec>");
            x.AppendLine("      <Command>" + Esc(command) + "</Command>");
            if (!string.IsNullOrEmpty(arguments)) x.AppendLine("      <Arguments>" + Esc(arguments) + "</Arguments>");
            x.AppendLine("    </Exec>");
            x.AppendLine("  </Actions>");
            x.AppendLine("</Task>");
            return x.ToString();
        }

        public static string ScheduleShutdownTaskName(string id) { return "ShutdownWidget_Sched_" + UserTag + "_" + id; }
        public static string ScheduleWarningTaskName(string id) { return "ShutdownWidget_SchedWarn_" + UserTag + "_" + id; }

        // Changes schedules everywhere (see ApplySchedules): each one replaces the one with the same id, or is added
        public static bool ApplyChanges(ref List<ShutdownSchedule> list, List<ShutdownSchedule> changed, out string error)
        {
            List<ShutdownSchedule> next = new List<ShutdownSchedule>(list);
            foreach (ShutdownSchedule s in changed)
            {
                next.Remove(ScheduleStore.Find(next, s.Id));
                next.Add(s);
            }
            return ApplySchedules(ref list, next, out error);
        }

        public static bool DeleteSchedule(ref List<ShutdownSchedule> list, string id, out string error)
        {
            List<ShutdownSchedule> next = new List<ShutdownSchedule>(list);
            next.Remove(ScheduleStore.Find(list, id));
            return ApplySchedules(ref list, next, out error);
        }

        // Stops every shutdown at this time: one-time ones are turned off, recurring ones skip that day and go on afterwards.
        // turnOffId: this schedule is turned off completely (null = none). false = nothing was changed.
        public static bool StopAt(ref List<ShutdownSchedule> list, DateTime target, string turnOffId, string reason, out string error)
        {
            error = null;
            List<string> log = new List<string>();
            List<ShutdownSchedule> next = new List<ShutdownSchedule>(list);
            for (int i = 0; i < next.Count; i++)
            {
                ShutdownSchedule s = next[i];
                bool runs = s.RunsAt(target), off = s.Enabled && (s.IsOneTime ? runs : string.Equals(s.Id, turnOffId, StringComparison.OrdinalIgnoreCase));
                if (!off && !runs) continue;
                next[i] = s = s.Clone();
                if (off) s.Enabled = false;
                else s.Skip(target);
                log.Add(off ? "schedule " + s.Id + " turned off " + reason : "the run of schedule " + s.Id + " at " + Ui.Stamp(target) + " " + reason);
            }
            if (log.Count == 0) return true;
            if (!ApplySchedules(ref list, next, out error)) return false;
            foreach (string line in log) Log.Write(line);
            return true;
        }

        // Changes the schedules everywhere: the file first, then the Windows tasks. next: the new list. Schedules that
        // change must be new objects in it (Clone).
        // If something fails, everything is put back and false is returned: what the widget shows is what will happen.
        static bool ApplySchedules(ref List<ShutdownSchedule> list, List<ShutdownSchedule> next, out string error)
        {
            List<ShutdownSchedule> old = list;
            next.Sort(ScheduleStore.ByTime);
            if (!ScheduleStore.Save(next, out error)) return false;

            // Schedules that get a run or days come first: for a moment there are two shutdowns for the same time, but never none
            List<string> changed = new List<string>();
            foreach (ShutdownSchedule s in next)
                if (!old.Contains(s))
                {
                    ShutdownSchedule previous = ScheduleStore.Find(old, s.Id);
                    bool more = s.IsOneTime ? s.Enabled && (previous == null || !previous.Covers(s.Target))
                                            : (s.ActiveDays & ~(previous != null ? previous.ActiveDays : 0)) != 0;
                    changed.Insert(more ? 0 : changed.Count, s.Id);
                }
            foreach (ShutdownSchedule s in old)
                if (ScheduleStore.Find(next, s.Id) == null) changed.Add(s.Id);

            string ignored;
            string savedModes = ScheduleStore.Modes(next);
            for (int i = 0; i < changed.Count; i++)
            {
                string note;
                if (SyncTasks(changed[i], ScheduleStore.Find(next, changed[i]), ScheduleStore.Find(old, changed[i]), out note))
                {
                    if (error == null) error = note;
                    continue;
                }

                error = note;
                List<ShutdownSchedule> back = new List<ShutdownSchedule>(old);
                for (int k = i - 1; k >= 0; k--)
                {
                    ShutdownSchedule previous = ScheduleStore.Find(old, changed[k]);
                    if (previous != null) back[back.IndexOf(previous)] = previous = previous.Clone();
                    SyncTasks(changed[k], previous, ScheduleStore.Find(next, changed[k]), out ignored);
                }
                ScheduleStore.Save(back, out ignored);
                list = back;
                return false;
            }
            list = next;
            if (ScheduleStore.Modes(next) != savedModes) ScheduleStore.Save(next, out ignored);

            foreach (string id in changed)
            {
                // Its alert is still to come, so it must appear even if another alert was already shown for the same shutdown time
                ShutdownSchedule s = ScheduleStore.Find(next, id);
                DateTime target;
                if (s != null && s.Enabled && s.AlertEnabled && TryGetActiveOrUpcomingOccurrence(s, DateTime.Now, out target) &&
                    !AlertIsDue(target.AddMinutes(-s.LeadMinutes)) && WarnMarker.WasShown(target)) WarnMarker.Clear(target);
            }
            return true;
        }

        // Makes the Windows tasks match the schedule s (null = deleted). previous: the schedule the tasks were registered for.
        // true = done: s.UsesTaskScheduler says who runs it, and error why it had to be the widget itself.
        // false = the previous tasks could not be removed and stay active.
        static bool SyncTasks(string id, ShutdownSchedule s, ShutdownSchedule previous, out string error)
        {
            error = null;
            if (s != null) s.AlertTaskFailed = false;
            bool registered = previous != null && previous.Enabled && previous.UsesTaskScheduler &&
                              !(previous.IsOneTime && previous.Target <= DateTime.Now); // the task of a one-time shutdown that is over does nothing
            if (s == null || !s.Enabled)
            {
                if (!DeleteScheduleTasks(id) && registered)
                {
                    error = "Task Scheduler did not remove the shutdown task.";
                    return false;
                }
                if (s != null) s.UsesTaskScheduler = true;
                return true;
            }

            string taskError;
            TaskPlan shutdowns = PlanShutdowns(s, DateTime.Now), alerts = PlanAlerts(s, shutdowns, DateTime.Now);
            string kind = s.IsOneTime ? "one-time" : "recurring";
            // The shutdown task does not run if its time was missed (sleep, etc.): no sudden shutdown on wake
            bool created = CreateTask(ScheduleShutdownTaskName(id), shutdowns,
                SystemExe("shutdown.exe"), Config.ShutdownArguments,
                "Shutdown Widget: " + kind + " shutdown.", 10, false, out taskError);
            bool ok = created;
            if (ok && alerts != null)
            {
                // The alert task runs as soon as possible if its time was missed (it only shows the alert if the shutdown is still to come)
                ok = CreateTask(ScheduleWarningTaskName(id), alerts,
                    Application.ExecutablePath, "--warn-schedule " + id,
                    "Shutdown Widget: alert before a " + kind + " shutdown.", AlertTimeLimit(s.LeadMinutes), true, out taskError);
            }
            else if (ok && registered && previous.AlertEnabled)
            {
                DeleteTask(ScheduleWarningTaskName(id));
            }

            if (!ok && !DeleteScheduleTasks(id))
            {
                if (created)
                {
                    // The shutdown task is registered and stays: the widget shows the alert that has no task
                    Log.Write("the alert task of schedule " + id + " could not be registered, the widget shows the alert itself: " + taskError);
                    s.AlertTaskFailed = true;
                    ok = true;
                }
                else if (registered)
                {
                    error = "Task Scheduler: " + taskError;
                    return false;
                }
            }
            s.UsesTaskScheduler = ok;
            if (!ok)
            {
                error = "Task Scheduler: " + taskError;
                Log.Write("Task Scheduler failed for schedule " + id + ", using fallback: " + taskError);
            }
            return true;
        }

        // Part of a weekly repetition: its first run, and the skipped run at which it ends (MaxValue = it goes on)
        struct Period
        {
            public DateTime From, Until;
        }

        // When a task starts: once, or every week on some days. Each skipped day splits the weekly repetition into two parts,
        // so a skipped run does not happen even if the widget is not opened in the meantime.
        sealed class TaskPlan
        {
            public DateTime Once;  // MinValue = weekly
            public int Days;       // 0 = once
            public List<Period> Weekly = new List<Period>();

            // Leaves out what is over at this time
            public void StartAt(DateTime now)
            {
                if (Days == 0) return;
                List<Period> next = new List<Period>();
                foreach (Period p in Weekly)
                {
                    DateTime run = now.Date.AddDays(-1) + p.From.TimeOfDay;
                    if (run < p.From) run = p.From;
                    while (run < p.Until && (run.AddMinutes(1) <= now || (Days & (1 << (int)run.DayOfWeek)) == 0)) run = run.AddDays(1);
                    if (run < p.Until) next.Add(new Period { From = run, Until = p.Until });
                }
                Weekly = next;
            }
        }

        static TaskPlan PlanShutdowns(ShutdownSchedule s, DateTime now)
        {
            if (s.IsOneTime) return new TaskPlan { Once = s.Target };
            TaskPlan plan = new TaskPlan { Days = s.ActiveDays };
            DateTime from = now.Date.AddMinutes(s.ShutdownMinutes);
            foreach (DateTime run in SkippedRuns(s, now.AddMinutes(-1))) // StartAt also counts a run as over after a minute
            {
                plan.Weekly.Add(new Period { From = from, Until = run });
                from = run.AddDays(1);
            }
            plan.Weekly.Add(new Period { From = from, Until = DateTime.MaxValue });
            plan.StartAt(now);
            return plan;
        }

        // null = there is no task for the alert: it is off, or that of a one-time shutdown is due by now. Then the widget shows it: its task would come too late
        static TaskPlan PlanAlerts(ShutdownSchedule s, TaskPlan shutdowns, DateTime now)
        {
            TimeSpan lead = TimeSpan.FromMinutes(s.LeadMinutes);
            if (!s.AlertEnabled || (s.IsOneTime && AlertIsDue(s.Target - lead))) return null;
            if (s.IsOneTime) return new TaskPlan { Once = s.Target - lead };
            TaskPlan plan = new TaskPlan
            {
                Days = AlertDays(s),
                Weekly = shutdowns.Weekly.ConvertAll(delegate(Period p)
                {
                    return new Period { From = p.From - lead, Until = p.Until == DateTime.MaxValue ? p.Until : p.Until - lead };
                })
            };
            plan.StartAt(now);
            return plan;
        }

        // The runs of a recurring schedule that are still to come and are skipped, in order
        public static List<DateTime> SkippedRuns(ShutdownSchedule s, DateTime now)
        {
            List<DateTime> runs = new List<DateTime>();
            foreach (DateTime day in s.SkipDates)
            {
                DateTime run = day.AddMinutes(s.ShutdownMinutes);
                if (!s.IsOneTime && run > now && s.Covers(run)) runs.Add(run);
            }
            runs.Sort();
            return runs;
        }

        // The shutdown task first: if it cannot be removed, its alert has to stay too
        static bool DeleteScheduleTasks(string id)
        {
            if (!DeleteTask(ScheduleShutdownTaskName(id))) return false;
            DeleteTask(ScheduleWarningTaskName(id)); // harmless if it stays: it checks the schedule before it shows an alert
            return true;
        }

        public enum TaskState { Unknown, Missing, Off, Different, Ok }

        static bool IsWrong(TaskState state)
        {
            return state != TaskState.Ok && state != TaskState.Unknown;
        }

        // Compares a registered task with what the widget shows.
        // thisProgram: it has to start this program (it does not after the program was moved to another folder).
        static TaskState CheckTask(string name, TaskPlan plan, DateTime now, bool thisProgram)
        {
            string xml;
            int code = Run(SystemExe("schtasks.exe"), "/query /tn \"" + name + "\" /xml /hresult", out xml);
            if (code == TaskNotFound) return TaskState.Missing;
            if (code != 0 || xml.IndexOf("<Task", StringComparison.Ordinal) < 0) return TaskState.Unknown;
            if (xml.IndexOf("<Enabled>false<", StringComparison.OrdinalIgnoreCase) >= 0) return TaskState.Off;

            int days = 0;
            for (int d = 0; d < 7; d++)
                if (xml.IndexOf("<" + XmlDays[d], StringComparison.Ordinal) >= 0) days |= 1 << d;
            bool same = days == plan.Days;
            TaskPlan found = new TaskPlan { Days = days };
            foreach (Match m in Regex.Matches(xml, "<(Time|Calendar)Trigger\\b(.*?)</\\1Trigger>", RegexOptions.Singleline))
            {
                DateTime start, end = DateTime.MaxValue;
                Match until = Regex.Match(m.Groups[2].Value, "<EndBoundary>([^<]*)<");
                if (!Ui.TryParseStamp(Regex.Match(m.Groups[2].Value, "<StartBoundary>([^<]*)<").Groups[1].Value, out start) ||
                    (until.Success && !Ui.TryParseStamp(until.Groups[1].Value, out end))) same = false;
                else if (m.Groups[1].Value == "Calendar") found.Weekly.Add(new Period { From = start, Until = until.Success ? end.AddMinutes(1) : end });
                else if (start > now) // single times in the past do nothing any more
                {
                    same &= start == plan.Once;
                    found.Once = start;
                }
            }
            found.StartAt(now);
            same &= (plan.Once <= now || found.Once == plan.Once) && found.Weekly.Count == plan.Weekly.Count &&
                    found.Weekly.TrueForAll(delegate(Period p) { return plan.Weekly.Contains(p); });
            if (same && thisProgram)
                same = xml.Replace("&apos;", "'").Replace("&amp;", "&").IndexOf(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0;
            return same ? TaskState.Ok : TaskState.Different;
        }

        // Finds enabled schedules whose Windows tasks do not do what the widget shows. Changes nothing, so it can run in the background.
        // full: also checks the program path in the alert task and whether schedules run by the widget itself can use tasks again.
        // canceled: one-time shutdowns whose shutdown task was deleted or turned off in Task Scheduler.
        public static List<string> FindSchedulesToRepair(List<ShutdownSchedule> list, bool full, out List<string> canceled)
        {
            List<string> ids = new List<string>();
            canceled = new List<string>();
            foreach (ShutdownSchedule s in list)
            {
                DateTime now = DateTime.Now, next;
                if (!s.Enabled || !TryGetActiveOrUpcomingOccurrence(s, now, out next)) continue;
                bool bad = full;
                if (s.UsesTaskScheduler)
                {
                    TaskPlan shutdowns = PlanShutdowns(s, now), alerts = PlanAlerts(s, shutdowns, now);
                    TaskState shutdown = CheckTask(ScheduleShutdownTaskName(s.Id), shutdowns, now, false);
                    if (s.IsOneTime && (shutdown == TaskState.Missing || shutdown == TaskState.Off))
                    {
                        canceled.Add(s.Id);
                        continue;
                    }
                    bad = IsWrong(shutdown) || (alerts != null && IsWrong(CheckTask(ScheduleWarningTaskName(s.Id), alerts, now, full)));
                }
                if (bad) ids.Add(s.Id);
            }
            return ids;
        }

        // Names of all tasks this program registered for this user (empty if they cannot be listed)
        public static List<string> ListScheduleTasks()
        {
            List<string> names = new List<string>();
            string output;
            if (Run(SystemExe("schtasks.exe"), "/query /fo csv /nh", out output) != 0) return names;
            foreach (string line in output.Split('\n'))
            {
                if (!line.StartsWith("\"\\", StringComparison.Ordinal)) continue;
                int end = line.IndexOf('"', 2);
                string name = end > 0 ? line.Substring(2, end - 2) : "";
                if (name.StartsWith(ScheduleShutdownTaskName(""), StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(ScheduleWarningTaskName(""), StringComparison.OrdinalIgnoreCase)) names.Add(name);
            }
            return names;
        }

        // Removes tasks that belong to no active schedule: they would shut down the PC although the widget shows nothing
        public static void DeleteLeftoverTasks(List<string> names, List<ShutdownSchedule> list)
        {
            foreach (string name in names)
            {
                bool used = false;
                foreach (ShutdownSchedule s in list)
                    if (s.Enabled && s.UsesTaskScheduler &&
                        (string.Equals(name, ScheduleShutdownTaskName(s.Id), StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(name, ScheduleWarningTaskName(s.Id), StringComparison.OrdinalIgnoreCase))) used = true;
                if (!used && DeleteTask(name)) Log.Write("removed a leftover task of a schedule that is off or deleted: " + name);
            }
        }

        // Days of the alert: the day before if the shutdown is after midnight and its alert is before midnight
        static int AlertDays(ShutdownSchedule s)
        {
            return s.AlertMinutes > s.ShutdownMinutes ? ShiftDaysBack(s.ActiveDays) : s.ActiveDays;
        }

        static int ShiftDaysBack(int mask)
        {
            int shifted = 0;
            for (int d = 0; d < 7; d++)
            {
                if ((mask & (1 << d)) != 0)
                    shifted |= (1 << ((d + 6) % 7));
            }
            return shifted;
        }

        public static bool TryGetActiveOrUpcomingOccurrence(ShutdownSchedule s, DateTime now, out DateTime target)
        {
            target = DateTime.MinValue;
            if (s == null) return false;
            if (s.IsOneTime)
            {
                target = s.Target;
                return s.Enabled && target.AddMinutes(1) > now;
            }
            if (s.ActiveDays == 0) return false;
            for (int offset = 0; offset <= 7 * (s.SkipDates.Length + 1); offset++) // each skipped day can put off the next run by a week
            {
                DateTime day = now.Date.AddDays(offset);
                if (s.IsSkipped(day) || (s.ActiveDays & (1 << (int)day.DayOfWeek)) == 0) continue;
                DateTime candidate = day.AddMinutes(s.ShutdownMinutes);
                if (candidate.AddMinutes(1) > now)
                {
                    target = candidate;
                    return true;
                }
            }
            return false;
        }

        // Whether a recurring schedule for this time goes on after that day
        public static bool RecursAfter(List<ShutdownSchedule> list, DateTime target)
        {
            return list.Exists(delegate(ShutdownSchedule s) { return !s.IsOneTime && s.Covers(target); });
        }

        // The run that the card of a recurring schedule offers to skip, or shows as skipped: the one that FindCurrentSchedule
        // finds, or would find without the skip (MinValue = none)
        public static DateTime RunToSkip(ShutdownSchedule s, DateTime now)
        {
            if (s.IsOneTime) return DateTime.MinValue;
            for (int offset = 0; offset <= 1; offset++)
            {
                DateTime run = now.Date.AddDays(offset).AddMinutes(s.ShutdownMinutes);
                if (run <= now || !s.Covers(run)) continue;
                return offset == 0 || (s.AlertEnabled && now >= run.AddMinutes(-s.LeadMinutes)) ? run : DateTime.MinValue;
            }
            return DateTime.MinValue;
        }

        // The shutdown to show below the clock: the next one-time shutdown today or tomorrow, or the next run of a recurring schedule
        // today (or after midnight, if its alert is already due). after: only later than this. target is DateTime.MaxValue if there is none
        public static ShutdownSchedule FindCurrentSchedule(List<ShutdownSchedule> list, DateTime now, out DateTime target, DateTime after = default(DateTime))
        {
            target = DateTime.MaxValue;
            ShutdownSchedule best = null;
            foreach (ShutdownSchedule s in list)
            {
                DateTime next;
                if (!s.Enabled || !TryGetActiveOrUpcomingOccurrence(s, now, out next) || next <= now || next <= after || next >= target) continue;
                if (next.Date > now.Date.AddDays(1)) continue;
                if (!s.IsOneTime && next.Date != now.Date && !(s.AlertEnabled && now >= next.AddMinutes(-s.LeadMinutes))) continue;
                target = next;
                best = s;
            }
            return best;
        }

        static string Esc(string s)
        {
            return SecurityElement.Escape(s);
        }

        static string SystemExe(string name)
        {
            string dir = Environment.SystemDirectory;
            return string.IsNullOrEmpty(dir) ? name : Path.Combine(dir, name);
        }

        static string GetUserTag()
        {
            try
            {
                SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
                if (user != null) return user.Value;
            }
            catch (Exception) { }

            StringBuilder sb = new StringBuilder();
            foreach (char c in Environment.UserName) sb.Append(c < 128 && char.IsLetterOrDigit(c) ? c : '_');
            return sb.ToString();
        }

        const int TaskNotFound = unchecked((int)0x80070002); // schtasks /hresult: there is no such task
        const int TimedOut = -2;
        const int RunTimeoutMs = 10000; // usually takes less than 0.1 seconds

        // Runs a program without a console window and returns its exit code (-1 = could not start it, TimedOut = it hung)
        static int Run(string file, string arguments, out string output)
        {
            output = "";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(file, arguments);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                Encoding enc = Native.OemEncoding();
                if (enc != null)
                {
                    psi.StandardOutputEncoding = enc;
                    psi.StandardErrorEncoding = enc;
                }

                using (Process p = Process.Start(psi))
                {
                    // Read both in the background: waiting for the output here would never end if the program hangs
                    var stdout = p.StandardOutput.ReadToEndAsync();
                    var stderr = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(RunTimeoutMs))
                    {
                        try { p.Kill(); } catch (Exception) { }
                        output = "timed out";
                        return TimedOut;
                    }
                    output = (stdout.Result + " " + stderr.Result).Trim();
                    return p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                output = ex.Message;
                return -1;
            }
        }
    }

    // ───────────────────────── Widget settings (position, size, always on top, minimized) ─────────────────────────
    sealed class WidgetSettings
    {
        public int X = int.MinValue;
        public int Y = int.MinValue;
        public bool TopMost;
        public float Zoom = 1f;         // size factor (1 = default size). Changed by dragging the widget's edges
        public bool Minimized;          // whether it was closed while minimized to the tray
        public bool ShowClock = true;   // show the current time in big digits instead of the time left to the next shutdown (view=clock)

        // Alert range: 1 minute to 23h 59m before the shutdown
        public const int MaxAlertMinutes = 23 * 60 + 59;
        public const int StartAlertMinutes = 10; // for a new schedule

        // Size factor range: 80% to 200%
        public const float MinZoom = 0.8f;
        public const float MaxZoom = 2f;

        // "22:00" -> 1320 (minutes after midnight)
        public static bool TryParseClock(string text, out int minutes)
        {
            minutes = -1;
            if (string.IsNullOrEmpty(text)) return false;
            string[] parts = text.Trim().Split(':');
            int h, m;
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out h) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out m) ||
                h < 0 || h > 23 || m < 0 || m > 59)
                return false;
            minutes = h * 60 + m;
            return true;
        }

        public static string FormatClock(int minutes)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", minutes / 60, minutes % 60);
        }

        static string FilePath
        {
            get { return Path.Combine(AppPaths.DataDir, "settings.ini"); }
        }

        public bool HasPosition
        {
            get { return X != int.MinValue && Y != int.MinValue; }
        }

        public static float ClampZoom(float zoom)
        {
            if (float.IsNaN(zoom) || float.IsInfinity(zoom)) return 1f;
            return Math.Max(MinZoom, Math.Min(MaxZoom, zoom));
        }

        public static WidgetSettings Load()
        {
            WidgetSettings s = new WidgetSettings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string raw in File.ReadAllLines(FilePath))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw.Substring(0, eq).Trim().ToLowerInvariant();
                    string value = raw.Substring(eq + 1).Trim();
                    int n;
                    float f;
                    if (key == "x" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                        s.X = n;
                    else if (key == "y" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                        s.Y = n;
                    else if (key == "topmost")
                        s.TopMost = value == "1";
                    else if (key == "zoom" && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out f))
                        s.Zoom = ClampZoom(f);
                    else if (key == "minimized")
                        s.Minimized = value == "1";
                    else if (key == "view")
                        s.ShowClock = value.ToLowerInvariant() != "countdown";
                }
            }
            catch (Exception) { }
            return s;
        }

        public void Save()
        {
            try
            {
                // If the position has not been chosen yet (default position), do not write x, y
                string position = HasPosition
                    ? string.Format(CultureInfo.InvariantCulture, "x={0}\r\ny={1}\r\n", X, Y)
                    : "";
                AppPaths.WriteFile(FilePath, position + string.Format(CultureInfo.InvariantCulture,
                    "topmost={0}\r\nzoom={1:0.###}\r\nminimized={2}\r\nview={3}\r\n",
                    TopMost ? 1 : 0, ClampZoom(Zoom), Minimized ? 1 : 0, ShowClock ? "clock" : "countdown"), Encoding.ASCII);
            }
            catch (Exception) { }
        }
    }

    static class StartupEntry
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "ShutdownWidget";

        static string Command
        {
            get { return "\"" + Application.ExecutablePath + "\""; }
        }

        public static bool IsEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    if (key == null) return false;
                    string value = key.GetValue(ValueName) as string;
                    return value != null && string.Equals(value, Command, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void Set(bool enabled)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enabled) key.SetValue(ValueName, Command, RegistryValueKind.String);
                else key.DeleteValue(ValueName, false);
            }
        }
    }

    // ───────────────────────── Design (Windows 11 dark theme colors) ─────────────────────────
    static class Theme
    {
        public static readonly Color Background = Color.FromArgb(0x18, 0x1B, 0x20);
        public static readonly Color DialogBackground = Color.FromArgb(0x22, 0x27, 0x30);
        public static readonly Color Border = Color.FromArgb(0x3F, 0x47, 0x56);
        public static readonly Color Text = Color.FromArgb(0xFF, 0xFF, 0xFF);
        public static readonly Color TextSecondary = Color.FromArgb(0xE2, 0xE8, 0xF0);
        public static readonly Color TextMuted = Color.FromArgb(0xB8, 0xC4, 0xD4);
        public static readonly Color Accent = Color.FromArgb(0x4C, 0xC2, 0xFF);
        public static readonly Color AccentHover = Color.FromArgb(0x5E, 0xCD, 0xFF);
        public static readonly Color AccentPressed = Color.FromArgb(0x3B, 0xAE, 0xE8);
        public static readonly Color OnAccent = Color.FromArgb(0x07, 0x13, 0x1C);
        public static readonly Color Neutral = Color.FromArgb(0x2A, 0x30, 0x3B);
        public static readonly Color NeutralHover = Color.FromArgb(0x34, 0x3B, 0x48);
        public static readonly Color NeutralPressed = Color.FromArgb(0x22, 0x27, 0x30);
        public static readonly Color Danger = Color.FromArgb(0xFF, 0x9E, 0xA9);
        public static readonly Color DangerBg = Color.FromArgb(0x3D, 0x22, 0x28);
        public static readonly Color DangerBgPressed = Color.FromArgb(0x32, 0x1B, 0x20);
        public static readonly Color DangerBorder = Color.FromArgb(0xFF, 0x7D, 0x8C);
        public static readonly Color PowerActive = Color.FromArgb(0xFF, 0x5C, 0x6C);
        public static readonly Color PowerActiveHalo = Color.FromArgb(46, 0xFF, 0x5C, 0x6C);
        public static readonly Color PowerIdle = Color.FromArgb(0x8B, 0x98, 0xAB);
        public static readonly Color Caution = Color.FromArgb(0xFC, 0xE1, 0x00);
        public static readonly Color Success = Color.FromArgb(0x6C, 0xCB, 0x5F);
        public static readonly Color Menu = Color.FromArgb(0x22, 0x27, 0x30);
        public static readonly Color MenuHover = Color.FromArgb(0x34, 0x3B, 0x48);
    }

    static class Ui
    {
        static float scale;

        // Pixel multiplier for the display scale (125%, 150% …)
        public static float Scale
        {
            get
            {
                if (scale <= 0f)
                {
                    scale = 1f;
                    try
                    {
                        using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                            if (g.DpiX > 96f) scale = g.DpiX / 96f;
                    }
                    catch (Exception) { }
                }
                return scale;
            }
        }

        public static int Px(float v)
        {
            return (int)Math.Round(v * Scale);
        }

        public static Rectangle Rect(float x, float y, float w, float h)
        {
            return new Rectangle(Px(x), Px(y), Px(w), Px(h));
        }

        static readonly string[] TextFamilies = { "Segoe UI", "Malgun Gothic" };
        static readonly string[] NumberFamilies = { "Segoe UI Semibold", "Segoe UI", "Malgun Gothic" };

        public static Font TextFont(float pt, FontStyle style)
        {
            return PickFont(TextFamilies, pt, style);
        }

        public static Font NumberFont(float pt)
        {
            return PickFont(NumberFamilies, pt, FontStyle.Regular);
        }

        static Font PickFont(string[] families, float pt, FontStyle style)
        {
            foreach (string family in families)
            {
                try
                {
                    Font f = new Font(family, pt, style, GraphicsUnit.Point);
                    if (string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase)) return f;
                    f.Dispose();
                }
                catch (Exception) { }
            }
            return new Font(FontFamily.GenericSansSerif, pt, style, GraphicsUnit.Point);
        }

        public static Icon AppIcon()
        {
            try
            {
                Icon icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (icon != null) return icon;
            }
            catch (Exception) { }
            return SystemIcons.Application;
        }

        public static void DrawText(Graphics g, string text, Font font, Rectangle r, Color color, TextFormatFlags flags)
        {
            TextRenderer.DrawText(g, text, font, r, color,
                flags | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping);
        }

        public static Size MeasureText(Graphics g, string text, Font font)
        {
            return TextRenderer.MeasureText(g, text, font, Size.Empty,
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        public static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            float d = radius * 2f;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        [ThreadStatic]
        static Dictionary<int, SolidBrush> brushCache;

        static SolidBrush GetCachedBrush(Color color)
        {
            if (brushCache == null) brushCache = new Dictionary<int, SolidBrush>(32);
            int key = color.ToArgb();
            SolidBrush b;
            if (!brushCache.TryGetValue(key, out b))
            {
                if (brushCache.Count >= 64) return null;
                b = new SolidBrush(color);
                brushCache[key] = b;
            }
            return b;
        }

        public static void FillRound(Graphics g, Color color, Rectangle r, float radius)
        {
            using (GraphicsPath p = RoundRect(r, radius))
            {
                SolidBrush cached = GetCachedBrush(color);
                if (cached != null)
                {
                    g.FillPath(cached, p);
                }
                else
                {
                    using (SolidBrush b = new SolidBrush(color))
                        g.FillPath(b, p);
                }
            }
        }

        public static void StrokeRound(Graphics g, Color color, Rectangle r, float radius)
        {
            using (GraphicsPath p = RoundRect(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f), radius))
            using (Pen pen = new Pen(color))
                g.DrawPath(pen, p);
        }

        // Power (⏻) icon
        public static void DrawPowerGlyph(Graphics g, Color color, RectangleF r, float width)
        {
            using (Pen p = new Pen(color, width))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                RectangleF arc = RectangleF.Inflate(r, -width / 2f, -width / 2f);
                g.DrawArc(p, arc, -58f, 296f);
                float cx = r.X + r.Width / 2f;
                g.DrawLine(p, cx, r.Y + width / 2f, cx, r.Y + r.Height * 0.48f);
            }
        }

        // Clock icon (circle with hands)
        public static void DrawClockGlyph(Graphics g, Color color, RectangleF r, float width)
        {
            using (Pen p = new Pen(color, width))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                RectangleF face = RectangleF.Inflate(r, -width / 2f, -width / 2f);
                g.DrawEllipse(p, face);
                float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
                g.DrawLine(p, cx, cy, cx, r.Y + r.Height * 0.24f);
                g.DrawLine(p, cx, cy, r.X + r.Width * 0.72f, cy);
            }
        }

        // Calendar / schedule icon
        public static void DrawCalendarGlyph(Graphics g, Color color, RectangleF r, float width)
        {
            using (Pen p = new Pen(color, width))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                float top = r.Top + r.Height * 0.18f;
                RectangleF box = new RectangleF(r.Left + width / 2f, top, r.Width - width, r.Bottom - top - width / 2f);
                using (GraphicsPath path = RoundRect(box, Math.Max(1.5f, r.Width * 0.14f)))
                    g.DrawPath(p, path);
                g.DrawLine(p, box.Left, top + box.Height * 0.34f, box.Right, top + box.Height * 0.34f);
                g.DrawLine(p, r.Left + r.Width * 0.30f, r.Top, r.Left + r.Width * 0.30f, top + r.Height * 0.10f);
                g.DrawLine(p, r.Left + r.Width * 0.70f, r.Top, r.Left + r.Width * 0.70f, top + r.Height * 0.10f);
            }
        }

        // Small arrowhead that points down (0, 1), up (0, -1), left (-1, 0) or right (1, 0)
        public static void DrawChevron(Graphics g, Color color, PointF center, int dx, int dy, float size, float width)
        {
            using (Pen p = new Pen(color, width))
            {
                p.StartCap = p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                PointF tip = new PointF(center.X + dx * size / 2f, center.Y + dy * size / 2f);
                PointF back = new PointF(center.X - dx * size / 2f, center.Y - dy * size / 2f);
                g.DrawLines(p, new PointF[] { new PointF(back.X + dy * size, back.Y + dx * size), tip, new PointF(back.X - dy * size, back.Y - dx * size) });
            }
        }

        // Left arrow (←) icon
        public static void DrawBackGlyph(Graphics g, Color color, RectangleF r, float width)
        {
            using (Pen p = new Pen(color, width))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                float cy = r.Top + r.Height / 2f;
                g.DrawLine(p, r.Right, cy, r.Left, cy);
                g.DrawLine(p, r.Left + r.Width * 0.42f, r.Top + r.Height * 0.14f, r.Left, cy);
                g.DrawLine(p, r.Left + r.Width * 0.42f, r.Bottom - r.Height * 0.14f, r.Left, cy);
            }
        }

        // Plus (+) icon
        public static void DrawPlusGlyph(Graphics g, Color color, RectangleF r, float width)
        {
            using (Pen p = new Pen(color, width))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                float cx = r.Left + r.Width / 2f, cy = r.Top + r.Height / 2f;
                g.DrawLine(p, cx, r.Top + width / 2f, cx, r.Bottom - width / 2f);
                g.DrawLine(p, r.Left + width / 2f, cy, r.Right - width / 2f, cy);
            }
        }

        // Pencil (edit) icon
        public static void DrawPencilGlyph(Graphics g, Color color, RectangleF r, float width)
        {
            using (Pen p = new Pen(color, width))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                float x = r.X, y = r.Y, w = r.Width, h = r.Height;
                PointF[] body = new PointF[]
                {
                    new PointF(x + w * 0.68f, y + h * 0.12f),
                    new PointF(x + w * 0.88f, y + h * 0.32f),
                    new PointF(x + w * 0.34f, y + h * 0.86f),
                    new PointF(x + w * 0.12f, y + h * 0.88f),
                    new PointF(x + w * 0.14f, y + h * 0.66f)
                };
                g.DrawPolygon(p, body);
                g.DrawLine(p, x + w * 0.56f, y + h * 0.24f, x + w * 0.76f, y + h * 0.44f);
            }
        }

        // Trash (delete) icon
        public static void DrawTrashGlyph(Graphics g, Color color, RectangleF r, float width)
        {
            using (Pen p = new Pen(color, width))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                float x = r.X, y = r.Y, w = r.Width, h = r.Height;
                // Lid & handle
                g.DrawLine(p, x + w * 0.14f, y + h * 0.24f, x + w * 0.86f, y + h * 0.24f);
                g.DrawLine(p, x + w * 0.36f, y + h * 0.12f, x + w * 0.64f, y + h * 0.12f);
                g.DrawLine(p, x + w * 0.36f, y + h * 0.12f, x + w * 0.36f, y + h * 0.24f);
                g.DrawLine(p, x + w * 0.64f, y + h * 0.12f, x + w * 0.64f, y + h * 0.24f);
                // Bin body
                PointF[] bin = new PointF[]
                {
                    new PointF(x + w * 0.22f, y + h * 0.26f),
                    new PointF(x + w * 0.28f, y + h * 0.88f),
                    new PointF(x + w * 0.72f, y + h * 0.88f),
                    new PointF(x + w * 0.78f, y + h * 0.26f)
                };
                g.DrawLines(p, bin);
                // Vertical ribs
                g.DrawLine(p, x + w * 0.42f, y + h * 0.42f, x + w * 0.43f, y + h * 0.74f);
                g.DrawLine(p, x + w * 0.58f, y + h * 0.42f, x + w * 0.57f, y + h * 0.74f);
            }
        }

        // Title bar power icon (red when shutdown is active, muted when idle — no circular background)
        public static void DrawPowerStatusIcon(Graphics g, RectangleF r, float strokeWidth, bool active)
        {
            DrawPowerGlyph(g, active ? Theme.PowerActive : Theme.PowerIdle, r, strokeWidth);
        }

        // Alert lead-time label for schedule cards (e.g. "Alert 10m before", "Alert 90m before", "No alert")
        public static string AlertBeforeTag(bool enabled, int leadMinutes)
        {
            if (!enabled || leadMinutes <= 0) return "No alert";
            return string.Format(CultureInfo.InvariantCulture, "Alert {0}m before", leadMinutes);
        }

        // "alert 10 min before"
        public static string AlertText(int minutes)
        {
            return minutes > 0 ? "alert " + minutes.ToString(CultureInfo.InvariantCulture) + " min before" : "no alert";
        }

        // "today at 22:00" -> "Today at 22:00"
        public static string Capital(string text)
        {
            return char.ToUpperInvariant(text[0]) + text.Substring(1);
        }

        // "alert 10 min before" -> "Alert 10 min before."
        public static string Sentence(string text)
        {
            return Capital(text) + ".";
        }

        public static void PlayAlertSound()
        {
            try { SystemSounds.Exclamation.Play(); } catch (Exception) { }
        }

        // Yellow circle + exclamation mark
        public static void DrawWarningIcon(Graphics g)
        {
            RectangleF ic = new RectangleF(Px(24), Px(24), Px(40), Px(40));
            using (SolidBrush b = new SolidBrush(Theme.Caution))
                g.FillEllipse(b, ic);
            float cx = ic.Left + ic.Width / 2f;
            using (Pen p = new Pen(Color.Black, 3.6f * Scale))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                g.DrawLine(p, cx, ic.Top + ic.Height * 0.24f, cx, ic.Top + ic.Height * 0.58f);
            }
            float dot = 4.2f * Scale;
            using (SolidBrush b = new SolidBrush(Color.Black))
                g.FillEllipse(b, cx - dot / 2f, ic.Top + ic.Height * 0.74f - dot / 2f, dot, dot);
        }

        // Material 3 style pill toggle switch
        public static void DrawToggleSwitch(Graphics g, Rectangle r, bool on, bool hover)
        {
            float rad = r.Height / 2f;
            Color track = on
                ? (hover ? Theme.AccentHover : Theme.Accent)
                : (hover ? Theme.NeutralHover : Theme.Neutral);
            FillRound(g, track, r, rad);
            if (!on) StrokeRound(g, Theme.TextMuted, r, rad);

            float pad = on ? r.Height * 0.14f : r.Height * 0.22f;
            float knob = r.Height - pad * 2f;
            float kx = on ? r.Right - pad - knob : r.Left + pad;
            float ky = r.Top + pad;
            Color knobColor = on ? Theme.OnAccent : Theme.TextMuted;
            SolidBrush cached = GetCachedBrush(knobColor);
            if (cached != null) g.FillEllipse(cached, kx, ky, knob, knob);
            else
            {
                using (SolidBrush b = new SolidBrush(knobColor))
                    g.FillEllipse(b, kx, ky, knob, knob);
            }
        }

        // Keeps the widget inside the screen (work area).
        // If the widget is larger than the work area, aligns it to the top-left.
        public static Point ClampToArea(Rectangle bounds, Rectangle area)
        {
            int x = Math.Max(area.Left, Math.Min(bounds.X, area.Right - bounds.Width));
            int y = Math.Max(area.Top, Math.Min(bounds.Y, area.Bottom - bounds.Height));
            return new Point(x, y);
        }

        public static string Countdown(TimeSpan t)
        {
            int total = t <= TimeSpan.Zero ? 0 : (int)Math.Ceiling(t.TotalSeconds);
            int h = total / 3600, m = (total % 3600) / 60, s = total % 60;
            return h > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", h, m, s)
                : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", m, s);
        }

        // For the tray tooltip: "1h 17m left", "9 min left"
        public static string TimeLeftShort(TimeSpan t)
        {
            int minutes = t <= TimeSpan.Zero ? 0 : (int)Math.Ceiling(t.TotalMinutes);
            return minutes >= 60
                ? string.Format(CultureInfo.InvariantCulture, "{0}h {1}m left", minutes / 60, minutes % 60)
                : string.Format(CultureInfo.InvariantCulture, "{0} min left", minutes);
        }

        public static string Minutes(int n)
        {
            return n == 1 ? "1 minute" : n.ToString(CultureInfo.InvariantCulture) + " minutes";
        }

        public static string Hm(DateTime t)
        {
            return t.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        // "today", "tomorrow" or "Thu, Dec 10"
        public static string DayWord(DateTime day, DateTime now)
        {
            return day.Date == now.Date ? "today" : day.Date == now.Date.AddDays(1) ? "tomorrow" : DateLabel(day);
        }

        // "today at 22:00", "tomorrow at 22:00", "on Thu, Dec 10 at 22:00". on: false = without "on", after words such as "set for"
        public static string When(DateTime target, DateTime now, bool on = true)
        {
            return (on && target.Date != now.Date && target.Date != now.Date.AddDays(1) ? "on " : "") + DayWord(target, now) + " at " + Hm(target);
        }

        // "today at 21:00 and 22:00", "today at 23:00 and tomorrow at 00:30"
        public static string When(List<DateTime> targets, DateTime now, bool on = true)
        {
            List<DateTime> sorted = new List<DateTime>(targets);
            sorted.Sort();
            List<string> parts = new List<string>();
            for (int i = 0; i < sorted.Count; i++)
                if (i == 0 || sorted[i].Date != sorted[i - 1].Date) parts.Add(When(sorted[i], now, on));
                else if (sorted[i] != sorted[i - 1]) parts.Add(Hm(sorted[i]));
            return And(parts);
        }

        // "a", "a and b", "a, b and c"
        public static string And(List<string> parts)
        {
            int last = parts.Count - 1;
            return last < 1 ? string.Concat(parts) : string.Join(", ", parts.GetRange(0, last).ToArray()) + " and " + parts[last];
        }

        // What happens to a schedule that gives way to a one-time shutdown
        public static string SkipText(DateTime day, DateTime now, bool several = false)
        {
            return (several ? " The recurring schedules skip " : " The recurring schedule skips ") +
                   DayWord(day, now) + " only.";
        }

        // "Tue, Dec 8"
        public static string DateLabel(DateTime d)
        {
            return d.ToString("ddd, MMM d", CultureInfo.InvariantCulture);
        }

        const string StampFormat = "yyyy-MM-dd'T'HH:mm:ss";

        // Time format for Windows tasks, the record of shown alerts and the log (e.g. 2026-12-08T22:00:00)
        public static string Stamp(DateTime t)
        {
            return t.ToString(StampFormat, CultureInfo.InvariantCulture);
        }

        public static bool TryParseStamp(string text, out DateTime time)
        {
            return DateTime.TryParseExact(text.Trim(), StampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
        }
    }

    // ───────────────────────── Desktop widget ─────────────────────────
    sealed class WidgetForm : Form, IMessageFilter
    {
        enum ViewMode { Main, ScheduleList, ScheduleEditor }

        // Base size (factor 1, logical pixels at 100% display scale): the clock, and the list or the editor that opens below it
        const float W = 360f, H = 146f, PanelH = 350f;
        const float EdgeGap = 24f;      // gap to the screen edges at the default position
        const float GripBand = 6f;      // dragging within this distance of an edge resizes
        const float GripCorner = 16f;   // within this distance of a corner, resizes diagonally

        // Resize grip: horizontal (-1 left, 1 right) and vertical (-1 top, 1 bottom) direction
        struct Grip
        {
            public readonly int X, Y;
            public Grip(int x, int y) { X = x; Y = y; }
            public bool IsNone { get { return X == 0 && Y == 0; } }
        }

        readonly WidgetSettings settings;
        readonly System.Windows.Forms.Timer timer;
        readonly DarkMenuRenderer menuRenderer;
        readonly ContextMenuStrip menu, trayMenu;
        readonly ToolStripMenuItem miTopMost, miStartup;
        readonly NotifyIcon tray;
        readonly Font fMenu, fMenuBold;
        readonly EventWaitHandle showSignal, shownSignal;
        RegisteredWaitHandle showWait;
        IntPtr raisedOver;         // window that was in front when reopened from the tray: not sent to the back while it is active

        // Task Scheduler mode: if the alert task has not shown the alert, the widget shows it after waiting this long
        const int BackupWarnDelaySeconds = 20;
        Font fTitle, fBig, fSide, fButton;
        float zoom = 1f;       // size factor chosen by the user
        float viewZoom = 1f;   // the one in use: smaller while the list is open and would not fit on the screen

        List<ShutdownSchedule> schedules = new List<ShutdownSchedule>();
        ViewMode viewMode = ViewMode.Main;
        ScheduleListPanel scheduleListPanel;
        ScheduleEditorPanel scheduleEditorPanel;
        Rectangle closedBounds;                 // while the list is open: where the widget was before and goes back to
        DateTime lastFallbackShutdown;          // last shutdown time the widget has handled itself
        bool cleanupFailed;                     // one-time shutdowns that are over could not be turned off: try again at the next check
        bool checkingTasks, fullCheckDone;      // background check of the Windows tasks
        bool asking;                            // a question or message is open
        bool chooseLater;                       // do not ask about two shutdowns for the same time again until the next start

        WarningForm warningForm;
        bool hoverList, hoverMenu, hoverMin;
        bool pressList, pressMin;
        bool hoverClock, pressClock;   // big number area (time left / clock): click to switch
        Point pressPoint;
        // State while resizing by dragging an edge
        Grip resizeGrip;               // grip being dragged (IsNone = not resizing)
        Rectangle resizeStart;         // widget bounds when the drag started
        Point resizeMouse;             // mouse position when the drag started (screen coordinates)
        Rectangle resizeArea;          // work area of the widget's monitor when the drag started
        readonly ToolTip tip;
        string tipText;
        bool raised;               // briefly raised to the top (desktop shown with Win+D, or reopened from the tray)
        bool suppressBottom;       // do not send to the back while a dialog is open
        bool askingToClose;        // the question before closing is open
        bool sessionEnding;        // Windows is shutting down or restarting, so closing must not ask
        bool drawOwnBorder;        // when rounded corners are not supported (Windows 10, etc.)
        bool startInTray;          // start in the tray if it was closed while minimized to the tray last time
        string trayText = "";
        int lastSecond = -1;
        int lastPaintMinute = -1;
        DateTime lastPoll = DateTime.MinValue;
        DateTime lastVerify = DateTime.MinValue;
        AppPaths.FileStamp lastSchedulesStamp;
        bool hasSchedulesStamp;

        float S { get { return viewZoom * Ui.Scale; } }
        int Z(float v) { return (int)Math.Round(v * S); }
        Rectangle ZRect(float x, float y, float w, float h) { return new Rectangle(Z(x), Z(y), Z(w), Z(h)); }

        // Buttons at the right of the title bar: [⋯ options] [– minimize]
        Rectangle MenuRect { get { return ZRect(W - 80, 8, 32, 26); } }
        Rectangle MinRect { get { return ZRect(W - 46, 8, 32, 26); } }
        // Big number area (clickable while there is a shutdown to count down to)
        Rectangle ClockRect { get { return ZRect(14, 42, W - 28, 46); } }
        // Names the next shutdowns, opens and closes the list of schedules
        Rectangle ListButtonRect { get { return ZRect(16, 96, W - 32, 38); } }
        bool ClockClickable { get { return FindFirst(DateTime.Now) != null; } }
        bool Expanded { get { return viewMode != ViewMode.Main; } }

        // The shutdown that the timer, the power icon and the tray icon show: the one that comes first
        sealed class FirstShutdown
        {
            public DateTime Target;
            public readonly List<DateTime> Later = new List<DateTime>(); // the shutdowns after it, in order

            // "Today 21:00", "Today 21:00, 22:00 +1", "Today 21:00, tomorrow 20:00"
            public string AllTimes(DateTime now)
            {
                string text = Ui.Capital(Ui.DayWord(Target, now)) + " " + Ui.Hm(Target);
                if (Later.Count > 0) text += ", " + (Later[0].Date == Target.Date ? "" : Ui.DayWord(Later[0], now) + " ") + Ui.Hm(Later[0]);
                return Later.Count > 1 ? text + " +" + (Later.Count - 1) : text;
            }
        }

        // null = nothing to show
        FirstShutdown FindFirst(DateTime now)
        {
            DateTime run;
            if (Scheduler.FindCurrentSchedule(schedules, now, out run) == null) return null;
            FirstShutdown first = new FirstShutdown { Target = run };
            while (Scheduler.FindCurrentSchedule(schedules, now, out run, run) != null) first.Later.Add(run);
            return first;
        }

        public WidgetForm(EventWaitHandle showSignal, EventWaitHandle shownSignal)
        {
            this.showSignal = showSignal;
            this.shownSignal = shownSignal;

            Text = Program.AppTitle;
            FormBorderStyle = FormBorderStyle.None;
            ControlBox = false;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Theme.Background;
            ForeColor = Theme.Text;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

            settings = WidgetSettings.Load();
            // If the saved size is larger than the current screen (moved to a smaller monitor), shrink to fit
            Rectangle startArea = settings.HasPosition
                ? Screen.FromPoint(new Point(settings.X, settings.Y)).WorkingArea
                : Screen.PrimaryScreen.WorkingArea;
            zoom = viewZoom = Math.Min(settings.Zoom, MaxZoomFor(startArea.Size));
            CreateFonts();
            ClientSize = new Size(Z(W), Z(H));
            TopMost = settings.TopMost;
            Location = InitialLocation();
            startInTray = settings.Minimized;

            // Widget menu
            menuRenderer = new DarkMenuRenderer();
            fMenu = Ui.TextFont(9f, FontStyle.Regular);
            fMenuBold = Ui.TextFont(9f, FontStyle.Bold);

            miTopMost = new ToolStripMenuItem("Always on top", null, delegate { ToggleTopMost(); });
            miStartup = new ToolStripMenuItem("Start with Windows", null, delegate { ToggleStartup(); });

            // Size is changed by dragging the widget's edges, not from the menu
            menu = new ContextMenuStrip();
            menu.Renderer = menuRenderer;
            menu.Font = fMenu;
            menu.Items.Add(miTopMost);
            menu.Items.Add(miStartup);
            menu.Items.Add(new ToolStripMenuItem("Reset position", null, delegate { ResetPosition(); }));
            menu.Items.Add(new ToolStripMenuItem("Reset size", null, delegate { ResetSize(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Close widget", null, delegate { Close(); }));
            menu.Opening += delegate
            {
                miTopMost.Checked = TopMost;
                miStartup.Checked = StartupEntry.IsEnabled();
            };
            menu.Closed += delegate
            {
                hoverMenu = false;
                Invalidate();
            };

            // Tooltips for the title bar buttons (⋯, –) on hover, shown even when the widget is inactive
            tip = new ToolTip();
            tip.ShowAlways = true;
            tip.InitialDelay = 400;

            // System tray icon (shown only when minimized)
            ToolStripMenuItem miShow = new ToolStripMenuItem("Show widget", null, delegate { RestoreFromTray(); });
            miShow.Font = fMenuBold;
            trayMenu = new ContextMenuStrip();
            trayMenu.Renderer = menuRenderer;
            trayMenu.Font = fMenu;
            trayMenu.Items.Add(miShow);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { Close(); }));

            tray = new NotifyIcon();
            tray.Icon = Ui.AppIcon();
            tray.Text = Program.AppTitle;
            tray.ContextMenuStrip = trayMenu;
            tray.MouseDoubleClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) RestoreFromTray();
            };

            InitSchedulePanels();
            RefreshSchedulesFromDisk();

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 250;
            timer.Tick += delegate { OnTick(); };

            Application.AddMessageFilter(this);
            // When the monitor setup changes (resolution change, monitor unplugged), fit back inside the screen
            try { SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged; } catch (Exception) { }
        }

        void InitSchedulePanels()
        {
            scheduleListPanel = new ScheduleListPanel();
            scheduleListPanel.Visible = false;
            scheduleListPanel.AddClicked += delegate { ShowScheduleEditor(null); };
            scheduleListPanel.EditRequested += delegate(object s, ScheduleEventArgs e) { ShowScheduleEditor(e.Schedule); };
            scheduleListPanel.ToggleRequested += delegate(object s, ScheduleEventArgs e) { ToggleScheduleEnabled(e.Schedule); };
            scheduleListPanel.SkipRequested += delegate(object s, ScheduleEventArgs e) { ToggleSkip(e.Schedule, e.Run); };
            scheduleListPanel.DeleteRequested += delegate(object s, ScheduleEventArgs e) { DeleteSchedule(e.Schedule); };
            Controls.Add(scheduleListPanel);

            scheduleEditorPanel = new ScheduleEditorPanel();
            scheduleEditorPanel.Visible = false;
            scheduleEditorPanel.CancelClicked += delegate { ShowScheduleList(); };
            scheduleEditorPanel.SaveRequested += delegate(object s, ScheduleEventArgs e) { SaveSchedule(e.Schedule); };
            scheduleEditorPanel.DeleteRequested += delegate(object s, ScheduleEventArgs e) { DeleteSchedule(e.Schedule); };
            Controls.Add(scheduleEditorPanel);
        }

        // ── The list and the editor below the clock ──
        void ShowScheduleList()
        {
            RefreshSchedulesFromDisk();
            scheduleListPanel.SetSchedules(schedules);
            OpenPanel(ViewMode.ScheduleList);
            scheduleListPanel.Focus();
        }

        void ShowScheduleEditor(ShutdownSchedule existing)
        {
            if (existing == null) scheduleEditorPanel.LoadForAdd();
            else scheduleEditorPanel.LoadForEdit(existing);
            OpenPanel(ViewMode.ScheduleEditor);
            scheduleEditorPanel.FocusFirstBox();
        }

        void OpenPanel(ViewMode mode)
        {
            bool wasOpen = Expanded;
            viewMode = mode;
            suppressBottom = true;
            SetTip(null);
            if (!wasOpen)
            {
                closedBounds = Bounds;
                Rectangle area = Screen.FromRectangle(closedBounds).WorkingArea;
                SetViewZoom(Math.Min(zoom, MaxZoomFor(area.Size)));
                Rectangle next = new Rectangle(closedBounds.Location, CurrentSize(viewZoom));
                next.Location = ClampLocation(next, area); // moves up if there is no room below
                Bounds = next;
                if (drawOwnBorder) UpdateRegion();
            }
            LayoutPanels();
            scheduleListPanel.Visible = mode == ViewMode.ScheduleList;
            scheduleEditorPanel.Visible = mode == ViewMode.ScheduleEditor;
            if (!TopMost) Native.SetZOrder(Handle, Native.HWND_TOP);
            Activate();
            RefreshHover();
            Invalidate();
        }

        // Closes the list: only the clock is left, at its place from before
        void ShowMainView()
        {
            if (!Expanded) return;
            viewMode = ViewMode.Main;
            suppressBottom = false;
            scheduleListPanel.Visible = scheduleEditorPanel.Visible = false;
            SetViewZoom(zoom);
            Rectangle restored = new Rectangle(closedBounds.Location, CurrentSize(viewZoom));
            restored.Location = ClampLocation(restored, Screen.FromRectangle(closedBounds).WorkingArea);
            Bounds = restored;
            if (drawOwnBorder) UpdateRegion();
            if (Visible && !TopMost && !raised) Native.SetZOrder(Handle, Native.HWND_BOTTOM);
            RefreshHover();
            Invalidate();
        }

        Size CurrentSize(float factor)
        {
            return new Size((int)Math.Round(W * factor * Ui.Scale), (int)Math.Round(CurrentBaseH * factor * Ui.Scale));
        }

        void SetViewZoom(float factor)
        {
            if (factor == viewZoom && fTitle != null) return;
            viewZoom = factor;
            CreateFonts();
        }

        void LayoutPanels()
        {
            Rectangle r = new Rectangle(0, Z(H), ClientSize.Width, ClientSize.Height - Z(H));
            scheduleListPanel.Bounds = scheduleEditorPanel.Bounds = r;
            scheduleListPanel.SetZoom(viewZoom);
            scheduleEditorPanel.SetZoom(viewZoom);
        }

        // The current version of a schedule: it may have been changed in the alert popup since the list was read
        ShutdownSchedule Latest(string id)
        {
            RefreshSchedulesFromDisk();
            return ScheduleStore.Find(schedules, id);
        }

        delegate bool ScheduleChange(ref List<ShutdownSchedule> list, out string error);

        // Changes schedules. updated: the one that was turned on or edited (null = none).
        // If it fails, nothing is changed, the user is told and false is returned.
        bool ChangeSchedules(ScheduleChange change, ShutdownSchedule updated, string failure)
        {
            string error;
            bool ok;
            Cursor = Cursors.WaitCursor;
            try
            {
                // Never save a list that could not be read completely: the other schedules would be lost
                ok = RefreshSchedulesFromDisk();
                if (ok) ok = change(ref schedules, out error);
                else error = "The schedule file could not be read.";
            }
            finally
            {
                Cursor = Cursors.Default;
            }

            if (ok) CloseStaleAlert();
            DateTime now = DateTime.Now, target;
            if (ok && updated != null && Scheduler.TryGetActiveOrUpcomingOccurrence(updated, now, out target))
            {
                // Turned on within the minute after its time: that run is over, do not shut down right away
                if (now >= target) lastFallbackShutdown = target;
                // If the alert time has already passed, show the alert right away
                else if (updated.AlertEnabled && Scheduler.AlertIsDue(target.AddMinutes(-updated.LeadMinutes)))
                    ShowScheduleWarning(updated, target);
            }

            ShowSchedules();
            if (!ok)
            {
                Log.Write(failure + " " + error);
                Ask(failure + "\n\n" + error, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else if (updated != null && updated.Enabled && !updated.UsesTaskScheduler && error != null)
            {
                Ask("Task Scheduler could not be used, so the widget itself will show the alert and shut down the PC at " +
                    WidgetSettings.FormatClock(updated.ShutdownMinutes) + ".\nKeep the widget running (minimizing to the tray is fine). " +
                    "If the widget is closed, the PC will not shut down.\n\n" + error, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            return ok;
        }

        // Shows the current list everywhere
        void ShowSchedules()
        {
            if (viewMode == ViewMode.ScheduleList) scheduleListPanel.SetSchedules(schedules);
            RefreshHover();
            Invalidate();
        }

        // Closes the alert if its shutdown was turned off, skipped or changed
        void CloseStaleAlert()
        {
            if (!PopupOpen) return;
            ShutdownSchedule s = ScheduleStore.Find(schedules, warningForm.ScheduleId);
            if (s != null && s.RunsAt(warningForm.Target)) return;
            WarnMarker.Clear(warningForm.Target); // another shutdown may be set for the same time now: its own alert must appear
            warningForm.Close();
        }

        void ToggleScheduleEnabled(ShutdownSchedule target)
        {
            ShutdownSchedule current = Latest(target.Id);
            if (current == null) return;
            ShutdownSchedule updated = current.Clone();
            updated.Enabled = !target.Enabled;
            List<ShutdownSchedule> changed = new List<ShutdownSchedule>();
            if (updated.Enabled)
            {
                updated.ClearAllSkips(); // it runs from its next time on
                if (updated.IsOneTime && !SetNextRun(updated)) return;
                if (ChooseForSchedule(updated, current, "This one stays off.", changed) != DialogResult.OK || !updated.Enabled) return;
                if (updated.IsOneTime && !StillAhead(updated.Target)) return;
            }
            if (!ApplyChoice(updated, changed, updated.Enabled
                    ? "The schedule could not be turned on."
                    : "The schedule could not be turned off. It is still active.")) return;
            Log.Write("schedule " + updated.Id + " (" + WidgetSettings.FormatClock(updated.ShutdownMinutes) + ", " +
                      updated.FormatDays() + ") " + (updated.Enabled ? "enabled" : "disabled"));
        }

        // A one-time shutdown is turned on: on its day or, if that is over, at the next time the clock shows its time.
        // If that is not today, asks first. false = no
        bool SetNextRun(ShutdownSchedule s)
        {
            DateTime now = DateTime.Now, target = Scheduler.NextTarget(now, TimeSpan.FromMinutes(s.ShutdownMinutes));
            if (Scheduler.IsAhead(s.Target, now)) return true;
            s.Target = target;
            if (target.Date == now.Date) return true;

            // A time after midnight on the coming night (e.g. 00:30 when it is 23:00), or the same time tomorrow because today's has passed
            bool tomorrow = target.Date == now.Date.AddDays(1);
            string reason;
            if (target - now > TimeSpan.FromDays(1)) // the time comes in a minute or less, so the next day's is used
                reason = tomorrow ? "Today's shutdown time ({0}) is less than a minute away."
                                  : "The shutdown time ({0}) is less than a minute away.";
            else if (target - now > TimeSpan.FromHours(12))
                reason = "Today's shutdown time ({0}) has already passed.";
            else
                reason = "The shutdown time ({0}) is after midnight.";
            string day = tomorrow ? "tomorrow (" + Ui.DateLabel(target) + ")" : Ui.DateLabel(target);
            return Ask(string.Format(reason + "\nSchedule the shutdown for {1} at {0}?", Ui.Hm(target), day),
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }

        // A question can stay open for a long time. If the time it asked about has passed meanwhile
        // (or is now less than a minute away), say so instead of scheduling a time that is already gone.
        bool StillAhead(DateTime target)
        {
            if (Scheduler.IsAhead(target, DateTime.Now)) return true;
            Ask("It is now too late for a shutdown at " + Ui.Hm(target) + ", so nothing was scheduled.", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        // "Skip today" on the card of a recurring schedule, or "Undo" after it. run: the run that this is about
        void ToggleSkip(ShutdownSchedule target, DateTime run)
        {
            ShutdownSchedule current = Latest(target.Id);
            bool undo = target.IsSkipped(run);
            if (current == null || !current.Covers(run) || current.IsSkipped(run) != undo) return; // changed meanwhile, and the card shows it
            ShutdownSchedule updated = current.Clone();
            List<ShutdownSchedule> changed = new List<ShutdownSchedule>();
            if (undo)
            {
                updated.ClearSkip(run);
                if (ChooseForSchedule(updated, current, "This one is turned off.", changed) != DialogResult.OK || updated.SameAs(current)) return;
            }
            else updated.Skip(run);
            if (!ApplyChoice(updated, changed, "The shutdown at " + Ui.Hm(run) + (undo ? " is still skipped." : " could not be skipped. It is still active."))) return;
            Log.Write("the run of schedule " + updated.Id + " at " + Ui.Stamp(run) + (undo ? " is active again" : " is skipped"));
        }

        // ── Several shutdowns for the same time or day ──
        // Shows the question which one to use, see ChoiceForm. both = null: they cannot both be used
        DialogResult Choose(string title, string text, string first, string second, string both = null, string cancel = "Cancel")
        {
            bool before = suppressBottom, wasAsking = asking;
            suppressBottom = asking = true;
            try
            {
                using (ChoiceForm form = new ChoiceForm(title, text, first, second, both, cancel))
                {
                    DialogResult answer = form.ShowDialog(this);
                    string name = answer == DialogResult.Yes ? first : answer == DialogResult.No ? second : answer == DialogResult.OK ? both : cancel;
                    Log.Write("asked which shutdown to use, answer: " + name.Split('\n')[0]);
                    return answer;
                }
            }
            finally
            {
                asking = wasAsking;
                suppressBottom = before;
                if (Visible && KeepAtBottom) Native.SetZOrder(Handle, Native.HWND_BOTTOM);
            }
        }

        const string SameTimeTitle = "Two shutdowns at the same time", SameDayTitle = "Two shutdowns on the same day";

        // The schedule s is about to be turned on or saved. If other shutdowns are set for the same days, asks which one to use and
        // changes s accordingly. current: s as it is now (null = new). changed: what has to be applied together with s.
        // off: what happens to a recurring schedule if no day is left for it.
        // OK = go on, No = the other shutdowns are used and nothing is changed, Cancel = nothing is changed.
        DialogResult ChooseForSchedule(ShutdownSchedule s, ShutdownSchedule current, string off, List<ShutdownSchedule> changed)
        {
            RefreshSchedulesFromDisk();
            if (s.IsOneTime) return ChooseForOneTime(s, current, changed);
            if (!ChooseBetweenSchedules(s, current, true, off, changed) || !ChooseBetweenSchedules(s, current, false, off, changed)) return DialogResult.Cancel;

            List<DateTime> days = new List<DateTime>(); // on which the PC is shut down once
            foreach (ShutdownSchedule o in schedules)
                if (o.IsOneTime && o.Enabled && o.Target > DateTime.Now && !days.Contains(o.Date)) days.Add(o.Date);
            foreach (DateTime day in days)
                foreach (bool sameTime in new bool[] { true, false })
                    if (!ChooseForDay(s, current, day, sameTime, changed)) return DialogResult.Cancel;
            return DialogResult.OK;
        }

        // Other shutdowns than s on this day that are still to come: those at this time, or those at other times
        List<ShutdownSchedule> OthersOn(ShutdownSchedule s, DateTime run, bool sameTime)
        {
            RefreshSchedulesFromDisk();
            DateTime now = DateTime.Now;
            return schedules.FindAll(delegate(ShutdownSchedule o)
            {
                DateTime other = o.RunOn(run);
                return other > now && (other == run) == sameTime && !string.Equals(o.Id, s.Id, StringComparison.OrdinalIgnoreCase);
            });
        }

        // The shutdown o gives way on the day of this run: it is turned off (one time) or skips the day (recurring)
        void GiveWay(ShutdownSchedule o, DateTime run, List<ShutdownSchedule> changed)
        {
            ShutdownSchedule other = Latest(o.Id); // it may have been changed in the alert while the question was open
            if (other == null || !other.RunsAt(run)) return;
            other = other.Clone();
            if (other.IsOneTime) other.Enabled = false;
            else other.Skip(run);
            changed.Add(other);
        }

        // The one-time shutdown s against all others on its day
        DialogResult ChooseForOneTime(ShutdownSchedule s, ShutdownSchedule current, List<ShutdownSchedule> changed)
        {
            if (current != null && current.RunsAt(s.Target)) return DialogResult.OK; // only its alert is changed
            foreach (bool sameTime in new bool[] { true, false })
            {
                List<ShutdownSchedule> others = OthersOn(s, s.Target, sameTime);
                if (others.Count == 0) continue;
                DateTime now = DateTime.Now;
                bool several = others.Count > 1, moved = current != null && current.Enabled && current.Target > now;
                int once = others.FindAll(delegate(ShutdownSchedule o) { return o.IsOneTime; }).Count, recurring = others.Count - once;
                List<DateTime> runs = others.ConvertAll(delegate(ShutdownSchedule o) { return o.RunOn(s.Date); });
                string what = once == 0 ? (several ? "Recurring shutdowns are" : "A recurring shutdown is")
                            : recurring == 0 ? (several ? "Other one-time shutdowns are" : "Another one-time shutdown is") : "Other shutdowns are";
                string keep = once == 0 ? (several ? "recurring shutdowns" : "recurring shutdown")
                            : recurring == 0 ? (several ? "other one-time shutdowns" : "other one-time shutdown") : "other shutdowns";
                DialogResult answer = Choose(
                    sameTime ? SameTimeTitle : several ? "Several shutdowns on the same day" : SameDayTitle,
                    what + " already set for " + Ui.When(runs, now, false) + (sameTime ? "" : ", the new one is for " + Ui.When(s.Target, now, false)) +
                    ". Which one do you want to use?",
                    "Use the new one-time shutdown\n" + Ui.Sentence(s.Describe()) +
                    (recurring > 0 ? Ui.SkipText(s.Date, now, recurring > 1) : "") +
                    (once > 0 ? once > 1 ? " The other one-time shutdowns are turned off." : " The other one-time shutdown is turned off." : "") +
                    (moved ? " The one set for " + Ui.When(current.Target, now, false) + " is replaced." : ""),
                    "Keep the " + keep + "\n" + DescribeAll(others) +
                    (moved ? " This one stays set for " + Ui.When(current.Target, now, false) + "."
                     : current != null ? " This one stays off." : " The new one is not scheduled."),
                    sameTime ? null : (several ? "Use all" : "Use both") + "\nThe PC shuts down " + Ui.When(new List<DateTime>(runs) { s.Target }, now) + ".");
                if (answer == DialogResult.No || answer == DialogResult.Cancel) return answer;
                if (answer == DialogResult.Yes)
                    foreach (ShutdownSchedule o in others) GiveWay(o, o.RunOn(s.Date), changed);
            }
            return DialogResult.OK;
        }

        // The recurring schedule s against the one-time shutdowns on this day, at the same time or at other times. false = cancel
        bool ChooseForDay(ShutdownSchedule s, ShutdownSchedule current, DateTime day, bool sameTime, List<ShutdownSchedule> changed)
        {
            DateTime now = DateTime.Now, run = s.RunOn(day);
            if (run <= now || (!sameTime && current != null && current.RunsAt(run))) return true; // no run on that day, or both were set before
            List<ShutdownSchedule> others = OthersOn(s, run, sameTime).FindAll(delegate(ShutdownSchedule o) { return o.IsOneTime; });
            if (others.Count == 0) return true;
            bool several = others.Count > 1;
            List<DateTime> runs = others.ConvertAll(delegate(ShutdownSchedule o) { return o.Target; });
            switch (Choose(sameTime ? SameTimeTitle : several ? "Several shutdowns on the same day" : SameDayTitle,
                (several ? "One-time shutdowns are" : "A one-time shutdown is") + " already set for " + Ui.When(runs, now, false) +
                (sameTime ? "" : ", this schedule runs " + Ui.When(run, now)) + ". Which one do you want to use on that day?",
                "Use the recurring schedule\n" + Ui.Sentence(s.Describe()) + (several ? " The one-time shutdowns are turned off." : " The one-time shutdown is turned off."),
                "Keep the one-time shutdown" + (several ? "s" : "") + "\n" + DescribeAll(others) + Ui.SkipText(run, now),
                sameTime ? null : (several ? "Use all" : "Use both") + "\nThe PC shuts down " + Ui.When(new List<DateTime>(runs) { run }, now) + "."))
            {
                case DialogResult.Yes:
                    foreach (ShutdownSchedule o in others) GiveWay(o, o.Target, changed);
                    return true;
                case DialogResult.No:
                    s.Skip(day); // even if it was canceled in its alert meanwhile: then there is no shutdown on that day
                    return true;
                case DialogResult.OK:
                    return true;
                default:
                    return false;
            }
        }

        // The same for other recurring schedules on the same days: those at the same time (they cannot both be used) or at other times
        bool ChooseBetweenSchedules(ShutdownSchedule s, ShutdownSchedule current, bool sameTime, string off, List<ShutdownSchedule> changed)
        {
            // Days on which s ran at this time before: other times on these days were set together with it, so they are not asked about again
            int before = !sameTime && current != null && current.SameTime(s) ? current.ActiveDays : 0;
            int shared = 0, turnedOff = 0;
            List<ShutdownSchedule> others = new List<ShutdownSchedule>();
            List<string> times = new List<string>();
            foreach (ShutdownSchedule o in schedules)
            {
                int days = s.SharedDays(o) & ~before;
                if (days == 0 || o.SameTime(s) != sameTime || string.Equals(o.Id, s.Id, StringComparison.OrdinalIgnoreCase)) continue;
                others.Add(o);
                string time = WidgetSettings.FormatClock(o.ShutdownMinutes);
                if (!times.Contains(time)) times.Add(time);
                shared |= days;
                if (days == o.DaysMask) turnedOff++;
            }
            if (others.Count == 0) return true;

            bool several = others.Count > 1;
            string on = ShutdownSchedule.OnDays(shared);
            int rest = s.DaysMask & ~shared;
            string loses = turnedOff == others.Count ? (several ? "The other schedules are turned off." : "The other schedule is turned off.")
                         : !several ? "The other schedule no longer runs " + on + "."
                         : "The other schedules no longer run " + on + "." + (turnedOff > 0 ? " Those without other days are turned off." : "");
            DialogResult answer = Choose(sameTime ? SameTimeTitle : several ? "Several shutdowns on the same days" : "Two shutdowns on the same days",
                (several ? "Other schedules already shut" : "Another schedule already shuts") + " down the PC at " + Ui.And(times) + " " + on +
                ". Which one do you want to use?",
                "Use this schedule\n" + Ui.Sentence(s.Describe()) + " " + loses,
                (several ? "Keep the other schedules\n" : "Keep the other schedule\n") + DescribeAll(others) + " " +
                (rest != 0 ? "This one runs " + ShutdownSchedule.OnDays(rest) + " only." : off),
                sameTime ? null : (several ? "Use all" : "Use both") + "\nThe PC shuts down at each of these times.");
            if (answer == DialogResult.No) s.RemoveDays(shared);
            if (answer == DialogResult.Yes)
                foreach (ShutdownSchedule o in others)
                {
                    ShutdownSchedule other = Latest(o.Id); // it may have been changed in the alert while the question was open
                    if (other == null || (other.SharedDays(s) & shared) == 0) continue;
                    other = other.Clone();
                    other.RemoveDays(shared);
                    changed.Add(other);
                }
            return answer != DialogResult.Cancel;
        }

        // Two shutdowns for the same time are left ("Decide later", or the file was edited by hand): asks which one to use.
        // "Decide later" keeps both until the next start. Canceling in the alert stops both of them.
        void ChooseForLeftovers()
        {
            const string both = " Until you choose, both stay set.";
            while (!asking && !chooseLater && !PopupOpen && !IsDisposed && RefreshSchedulesFromDisk())
            {
                DateTime now = DateTime.Now;
                List<ShutdownSchedule> same = new List<ShutdownSchedule>();
                ShutdownSchedule x = schedules.Find(delegate(ShutdownSchedule s)
                {
                    if (!s.IsOneTime || !s.Enabled || s.Target <= now) return false;
                    same = OthersOn(s, s.Target, true);
                    return same.Count > 0;
                });
                if (x != null)
                {
                    int once = same.FindAll(delegate(ShutdownSchedule s) { return s.IsOneTime; }).Count;
                    DialogResult answer = Choose(SameTimeTitle, (once > 0 ? "Two shutdowns" : "A one-time and a recurring shutdown") + " are both set for " +
                        Ui.When(x.Target, now, false) + ". Which one do you want to use on that day?" + both,
                        "Use the one-time shutdown\n" + Ui.Sentence(x.Describe()) +
                        (once > 0 ? " The other one is turned off." : Ui.SkipText(x.Target, now, same.Count > 1)),
                        (once > 0 ? "Use the other shutdown\n" : "Use the recurring schedule\n") + DescribeAll(same) + " The one-time shutdown is turned off.",
                        cancel: "Decide later");
                    List<ShutdownSchedule> changed = new List<ShutdownSchedule>();
                    if (answer == DialogResult.Yes)
                        foreach (ShutdownSchedule o in same) GiveWay(o, x.Target, changed);
                    else if (answer == DialogResult.No) GiveWay(x, x.Target, changed);
                    else chooseLater = true;
                    if (changed.Count > 0 && !ApplyChoice(null, changed, "The other shutdown could not be stopped. Both are still set.")) chooseLater = true;
                    continue;
                }

                ShutdownSchedule a = null, b = null;
                foreach (ShutdownSchedule s in schedules)
                    foreach (ShutdownSchedule o in schedules)
                        if (a == null && s != o && s.SameTime(o) && s.SharedDays(o) != 0) { a = s; b = o; }
                if (a == null) return;
                int shared = a.SharedDays(b);
                string on = ShutdownSchedule.OnDays(shared);
                DialogResult chosen = Choose(SameTimeTitle, "Two recurring schedules both shut down the PC at " + WidgetSettings.FormatClock(a.ShutdownMinutes) + " " + on +
                    ". Which one do you want to use?" + both,
                    "Use \"" + a.Describe() + "\"\nThe other schedule " + (shared == b.DaysMask ? "is turned off." : "no longer runs " + on + "."),
                    "Use \"" + b.Describe() + "\"\nThe other schedule " + (shared == a.DaysMask ? "is turned off." : "no longer runs " + on + "."), cancel: "Decide later");
                if (chosen == DialogResult.Cancel) chooseLater = true;
                else
                {
                    ShutdownSchedule other = Latest(chosen == DialogResult.Yes ? b.Id : a.Id);
                    ShutdownSchedule used = chosen == DialogResult.Yes ? a : b;
                    if (other == null || !other.SameTime(used) || other.SharedDays(used) == 0) continue; // changed in the alert meanwhile
                    other = other.Clone();
                    other.RemoveDays(shared);
                    chooseLater = !ApplyChoice(null, new List<ShutdownSchedule> { other }, "Both schedules are still active.");
                }
            }
        }

        static string DescribeAll(List<ShutdownSchedule> list)
        {
            return Ui.Sentence(string.Join("; ", list.ConvertAll(delegate(ShutdownSchedule s) { return s.Describe(); }).ToArray()));
        }

        // Applies the answers together with the schedule that was turned on, turned off or saved (null = none)
        bool ApplyChoice(ShutdownSchedule updated, List<ShutdownSchedule> changed, string failure)
        {
            if (updated != null) changed.Add(updated);
            return ChangeSchedules(delegate(ref List<ShutdownSchedule> list, out string error)
            {
                return Scheduler.ApplyChanges(ref list, changed, out error);
            }, updated, failure);
        }

        void SaveSchedule(ShutdownSchedule saved)
        {
            ShutdownSchedule current = Latest(saved.Id);
            bool added = current == null;
            if (added && saved.IsOneTime)
            {
                // One that is over is used again, so there is one card for each time. One that is turned off keeps its card for its day
                current = schedules.Find(delegate(ShutdownSchedule s)
                {
                    return s.IsOneTime && s.SameTime(saved) && (s.Target == saved.Target || (!s.Enabled && s.Target <= DateTime.Now));
                });
                if (current != null) saved.Id = current.Id;
            }
            else if (current != null) saved.Enabled = current.Enabled; // it may have been turned off in the alert while it was edited
            saved.ClearAllSkips(); // it runs from its next time on
            List<ShutdownSchedule> changed = new List<ShutdownSchedule>();
            if (saved.Enabled)
            {
                DialogResult answer = ChooseForSchedule(saved, current, "This one is saved, but turned off.", changed);
                if (answer == DialogResult.No) ShowScheduleList();
                if (answer != DialogResult.OK) return; // Cancel: back to the editor
                ShutdownSchedule latest = Latest(saved.Id);
                if (current != null && current.Enabled && latest != null && !latest.Enabled) saved.Enabled = false; // or while the question was open
                else if (saved.IsOneTime && !(latest != null && latest.RunsAt(saved.Target)) && !StillAhead(saved.Target)) return;
            }
            if (!ApplyChoice(saved, changed, "The schedule could not be saved.")) return;
            Log.Write((added ? "added" : "updated") + " schedule " + saved.Id + ": " +
                      WidgetSettings.FormatClock(saved.ShutdownMinutes) + " (" + saved.FormatDays() + "), " +
                      (saved.AlertEnabled ? "alert " + WidgetSettings.FormatClock(saved.AlertMinutes) : "no alert"));
            ShowScheduleList();
        }

        void DeleteSchedule(ShutdownSchedule target)
        {
            string time = WidgetSettings.FormatClock(target.ShutdownMinutes);
            string question = target.IsOneTime ? "Delete the one-time shutdown at " + time + "?" : "Delete the " + time + " (" + target.FormatDays() + ") schedule?";
            if (Ask(question, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            if (!ChangeSchedules(delegate(ref List<ShutdownSchedule> list, out string error)
                {
                    return Scheduler.DeleteSchedule(ref list, target.Id, out error);
                }, null, "The schedule could not be deleted. It is still active.")) return;
            Log.Write("deleted schedule " + target.Id);
            ShowScheduleList();
        }

        // Turns off one-time shutdowns without a question. They stay in the list. false = the file could not be saved
        bool TurnOffOneTime(Predicate<ShutdownSchedule> which, string reason)
        {
            List<ShutdownSchedule> changed = schedules.FindAll(delegate(ShutdownSchedule s) { return s.IsOneTime && s.Enabled && which(s); })
                .ConvertAll(delegate(ShutdownSchedule s) { return s.Clone(); });
            if (changed.Count == 0) return true;
            changed.ForEach(delegate(ShutdownSchedule s) { s.Enabled = false; });
            string error;
            if (!Scheduler.ApplyChanges(ref schedules, changed, out error)) return false;
            foreach (ShutdownSchedule s in changed) Log.Write("schedule " + s.Id + " (" + Ui.Stamp(s.Target) + ") turned off: " + reason);
            CloseStaleAlert();
            ShowSchedules();
            return true;
        }

        // Background check at start and every 5 minutes: do the Windows tasks still match what the widget shows?
        // Only the check runs in the background. Changes are made here, where nothing else can change the schedules at the same time.
        void CheckScheduleTasks()
        {
            if (checkingTasks) return;
            checkingTasks = true;
            bool full = !fullCheckDone;
            List<ShutdownSchedule> list = schedules;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<string> canceled, repair = Scheduler.FindSchedulesToRepair(list, full, out canceled);
                List<string> tasks = full ? Scheduler.ListScheduleTasks() : new List<string>();
                try
                {
                    BeginInvoke(new MethodInvoker(delegate
                    {
                        checkingTasks = false;
                        FinishTaskCheck(list, repair, canceled, tasks, full);
                    }));
                }
                catch (Exception) { } // the widget was closed
            });
        }

        void FinishTaskCheck(List<ShutdownSchedule> seen, List<string> repair, List<string> canceled, List<string> tasks, bool full)
        {
            if (!RefreshSchedulesFromDisk()) return;
            if (full) fullCheckDone = true;
            Predicate<ShutdownSchedule> unchanged = delegate(ShutdownSchedule s) { return s.SameAs(ScheduleStore.Find(seen, s.Id)); }; // since the check
            TurnOffOneTime(delegate(ShutdownSchedule s) { return canceled.Contains(s.Id) && unchanged(s); },
                "its task was deleted or turned off in Task Scheduler");
            foreach (string id in repair)
            {
                ShutdownSchedule current = ScheduleStore.Find(schedules, id);
                if (current == null || !unchanged(current)) continue;
                ShutdownSchedule updated = current.Clone();
                string error;
                if (Scheduler.ApplyChanges(ref schedules, new List<ShutdownSchedule> { updated }, out error) && updated.UsesTaskScheduler)
                    Log.Write("registered the tasks of schedule " + id + " again (missing, turned off or different)");
            }
            Scheduler.DeleteLeftoverTasks(tasks, schedules);
            ChooseForLeftovers();
        }

        public bool PreFilterMessage(ref Message m)
        {
            const int WM_MOUSEWHEEL = 0x020A;
            const int WM_KEYDOWN = 0x0100;
            if (!Visible || IsDisposed || !Expanded) return false;

            Control src = Control.FromChildHandle(m.HWnd);
            if (src == null || src.FindForm() != this) return false;

            if (m.Msg == WM_MOUSEWHEEL)
            {
                long lp = m.LParam.ToInt64();
                Point pt = new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);

                if (viewMode == ViewMode.ScheduleEditor && scheduleEditorPanel != null)
                {
                    if (scheduleEditorPanel.ScrollCalendar(pt, delta)) return true;
                    TimeUpDown[] boxes = scheduleEditorPanel.TimeBoxes;
                    foreach (TimeUpDown b in boxes)
                    {
                        if (b.Visible && b.Enabled && b.RectangleToScreen(b.ClientRectangle).Contains(pt))
                        {
                            b.HandleWheel(delta);
                            return true;
                        }
                    }
                }
                else if (viewMode == ViewMode.ScheduleList && scheduleListPanel != null)
                {
                    if (scheduleListPanel.RectangleToScreen(scheduleListPanel.ClientRectangle).Contains(pt))
                    {
                        scheduleListPanel.HandleWheel(delta);
                        return true;
                    }
                }
            }
            else if (m.Msg == WM_KEYDOWN)
            {
                Keys key = (Keys)(int)(m.WParam.ToInt64() & 0xFFFF);
                // The boxes behind the calendar must not get the focus while it is open
                if ((key == Keys.Escape || key == Keys.Enter || key == Keys.Tab) && viewMode == ViewMode.ScheduleEditor && scheduleEditorPanel.CloseCalendar()) return true;
                if (key == Keys.Escape)
                {
                    if (viewMode == ViewMode.ScheduleEditor) ShowScheduleList();
                    else ShowMainView();
                    return true;
                }
                if (key == Keys.Enter && viewMode == ViewMode.ScheduleEditor)
                {
                    scheduleEditorPanel.TryCommitAndSave();
                    return true;
                }
            }
            return false;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW: not shown on the taskbar or in Alt+Tab
                return cp;
            }
        }

        // If it was closed while minimized to the tray, start as a tray icon without showing the window
        protected override void SetVisibleCore(bool value)
        {
            if (value && startInTray)
            {
                startInTray = false;
                if (!IsHandleCreated) CreateHandle();
                ShowTrayIcon();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (Native.TryRoundCorners(Handle))
            {
                Native.TrySetBorderColor(Handle, Theme.Border);
            }
            else
            {
                drawOwnBorder = true;
                UpdateRegion();
            }

            if (timer != null) timer.Start();

            // Running the program again shows the widget that is already running
            if (showSignal != null && showWait == null)
            {
                try
                {
                    showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, delegate
                    {
                        try
                        {
                            if (IsHandleCreated && !IsDisposed) BeginInvoke(new MethodInvoker(OnShowRequested));
                        }
                        catch (Exception) { }
                    }, null, Timeout.Infinite, false);
                }
                catch (Exception) { }
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (!TopMost && !raised) Native.SetZOrder(Handle, Native.HWND_BOTTOM);
            OnTick();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_WINDOWPOSCHANGING && KeepAtBottom)
            {
                // Like a desktop widget, always stay behind other windows
                Native.ForceBottom(m.LParam);
            }
            else if (m.Msg == Native.WM_CLOSE || m.Msg == Native.WM_QUERYENDSESSION)
            {
                // Not taken from CloseReason: that keeps saying "Windows shuts down" after a shutdown that was stopped
                sessionEnding = m.Msg == Native.WM_QUERYENDSESSION;
            }
            else if (m.Msg == Native.WM_MOVING)
            {
                // While dragging, keep it from leaving the screen entirely (based on the monitor under the mouse)
                Rectangle rc;
                if (Native.TryReadRect(m.LParam, out rc))
                {
                    Point p = ClampLocation(rc, Screen.FromPoint(Cursor.Position).WorkingArea);
                    if (p != rc.Location)
                    {
                        rc.Location = p;
                        Native.WriteRect(m.LParam, rc);
                    }
                }
            }
            base.WndProc(ref m);
        }

        bool KeepAtBottom
        {
            get { return Native.IsWindows && !TopMost && !raised && !suppressBottom; }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized && IsHandleCreated)
                BeginInvoke(new MethodInvoker(delegate { WindowState = FormWindowState.Normal; }));
        }

        bool PopupOpen { get { return warningForm != null && !warningForm.IsDisposed; } }

        void OnTick()
        {
            DateTime now = DateTime.Now;

            // In the tray there is nothing to draw, so wake up less often
            int interval = Visible ? 250 : 1000;
            if (timer.Interval != interval) timer.Interval = interval;

            // Check every 2 seconds whether it was cancelled elsewhere (e.g. the alert popup); check Task Scheduler every 5 minutes
            if (Math.Abs((now - lastPoll).TotalSeconds) >= 2)
            {
                bool first = lastPoll == DateTime.MinValue;
                lastPoll = now;
                bool verify = Math.Abs((now - lastVerify).TotalMinutes) >= 5;
                if (verify)
                {
                    lastVerify = now;
                    cleanupFailed = false;
                }
                // The PC was shut down at that time and started again, or it was asleep, or the shutdown was blocked
                if (RefreshSchedulesFromDisk() && !cleanupFailed)
                    cleanupFailed = !TurnOffOneTime(delegate(ShutdownSchedule s) { return now > s.Target.AddMinutes(3); }, "its time has passed");
                if (first || verify) CheckScheduleTasks();
            }

            if (Visible && !TopMost && !Expanded) KeepOnDesktop();

            if (now.Second != lastSecond)
            {
                lastSecond = now.Second;
                CheckSchedules(now); // alerts and shutdowns that are up to the widget
                if (tray.Visible) UpdateTrayText(now);

                if (Visible)
                {
                    int minuteKey = now.DayOfYear * 1440 + now.Hour * 60 + now.Minute;
                    bool newMinute = minuteKey != lastPaintMinute;
                    lastPaintMinute = minuteKey;
                    if (newMinute || (!settings.ShowClock && ClockClickable)) Invalidate();
                    if (newMinute && viewMode == ViewMode.ScheduleList) scheduleListPanel.Invalidate(); // "Today", "Skip today"
                    if (viewMode == ViewMode.ScheduleEditor) scheduleEditorPanel.RefreshDay(); // the chosen time may have just passed
                }
            }
        }

        // Takes over changes made by the alert popup. false = the file cannot be read right now (schedules may be out of date)
        bool RefreshSchedulesFromDisk()
        {
            AppPaths.FileStamp stamp = ScheduleStore.GetFileStamp();
            if (hasSchedulesStamp && stamp.SameAs(lastSchedulesStamp)) return true;

            List<ShutdownSchedule> latest;
            if (!ScheduleStore.TryLoad(out latest)) return false; // keep the current list and try again next time
            lastSchedulesStamp = stamp;
            hasSchedulesStamp = true;
            if (!ScheduleStore.SameList(schedules, latest))
            {
                schedules = latest;
                ShowSchedules();
            }
            return true;
        }

        // Task Scheduler shows the alerts and shuts down the PC. The widget shows an alert that did not appear in time, and it does
        // both itself for a schedule that has no tasks (fallback). While another alert is open, the next one waits until it is closed.
        void CheckSchedules(DateTime now)
        {
            RefreshSchedulesFromDisk(); // one of them may have been turned off in the alert a moment ago
            for (int i = 0; i < schedules.Count; i++)
            {
                ShutdownSchedule s = schedules[i];
                if (!s.Enabled) continue;

                DateTime target;
                if (!Scheduler.TryGetActiveOrUpcomingOccurrence(s, now, out target)) continue;

                if (s.AlertEnabled && now < target)
                {
                    DateTime warnAt = target.AddMinutes(-s.LeadMinutes);
                    DateTime due = s.UsesTaskScheduler ? warnAt.AddSeconds(BackupWarnDelaySeconds) : warnAt;
                    if (now >= due && ShowScheduleWarning(s, target) && s.UsesTaskScheduler && !s.AlertTaskFailed)
                        LogTaskStateLater(Scheduler.ScheduleWarningTaskName(s.Id)); // it should have shown the alert
                }

                // Not if more than 1 minute late, e.g. after sleep
                if (!s.UsesTaskScheduler && now >= target && now < target.AddMinutes(1) && lastFallbackShutdown != target)
                {
                    lastFallbackShutdown = target;
                    Log.Write("running fallback shutdown.exe for schedule " + s.Id);
                    Scheduler.ShutdownNow();
                }
            }
        }

        // Shows the alert unless it was already shown or another one is open. true = it was shown
        bool ShowScheduleWarning(ShutdownSchedule s, DateTime target)
        {
            if (PopupOpen || !WarnMarker.TryClaim(target)) return false;
            Log.Write("showing alert for schedule " + s.Id + " (" + Ui.Stamp(target) + ")");
            warningForm = new WarningForm(target, s);
            warningForm.FormClosed += delegate
            {
                warningForm = null;
                RefreshSchedulesFromDisk();
            };
            warningForm.Show();
            return true;
        }

        // So the widget is visible with Win+D (show desktop), raise it to the top briefly when the desktop is activated.
        // When another window is activated, send it to the back again.
        void KeepOnDesktop()
        {
            int kind = Native.ForegroundKind();
            if (kind == Native.FgOwn)
            {
                raisedOver = IntPtr.Zero; // if the widget itself was clicked, send it to the back when another window is activated later
            }
            else if (kind == Native.FgDesktop && !raised)
            {
                raised = true;
                raisedOver = IntPtr.Zero;
                Native.SetZOrder(Handle, Native.HWND_TOPMOST);
            }
            else if (kind == Native.FgOther && raised &&
                     (raisedOver == IntPtr.Zero || Native.Foreground() != raisedOver))
            {
                // When another window is activated, go back to the desktop (the very back)
                raised = false;
                raisedOver = IntPtr.Zero;
                Native.SetZOrder(Handle, Native.HWND_NOTOPMOST);
                Native.SetZOrder(Handle, Native.HWND_BOTTOM);
            }
        }

        // ── Screen bounds ──
        Point ClampLocation(Rectangle bounds, Rectangle area)
        {
            return Ui.ClampToArea(bounds, area);
        }

        Point ClampToScreen(Point location)
        {
            Rectangle r = new Rectangle(location, Size);
            return ClampLocation(r, Screen.FromRectangle(r).WorkingArea);
        }

        void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new EventHandler(OnDisplaySettingsChanged), sender, e); } catch (Exception) { }
                return;
            }
            if (Expanded) ShowMainView();
            // If the screen got too small for the widget, shrink it (the saved size is kept and comes back on a later run once the screen is larger)
            Rectangle area = Screen.FromRectangle(Bounds).WorkingArea;
            if (zoom > MaxZoomFor(area.Size) + 0.001f)
                ApplyZoom(MaxZoomFor(area.Size), Bounds, false, false, area);
            Location = ClampToScreen(Location);
        }

        // ── Size ──
        void CreateFonts()
        {
            DisposeFonts();
            fTitle = Ui.TextFont(10f * viewZoom, FontStyle.Bold);
            fBig = Ui.NumberFont(26f * viewZoom);
            fSide = Ui.TextFont(9.8f * viewZoom, FontStyle.Bold);
            fButton = Ui.TextFont(10f * viewZoom, FontStyle.Bold);
        }

        void DisposeFonts()
        {
            foreach (Font f in new Font[] { fTitle, fBig, fSide, fButton })
                if (f != null) f.Dispose();
            fTitle = fBig = fSide = fButton = null;
        }

        float CurrentBaseH
        {
            get { return Expanded ? H + PanelH : H; }
        }

        // Largest size factor that fits a work area of this size (never below the minimum factor)
        float MaxZoomFor(Size area)
        {
            float z = Math.Min(area.Width / (W * Ui.Scale), area.Height / (CurrentBaseH * Ui.Scale));
            return Math.Max(WidgetSettings.MinZoom, Math.Min(WidgetSettings.MaxZoom, z));
        }

        // Changes the size factor and repositions around the anchored edges.
        // The aspect ratio is kept; text and buttons grow or shrink together.
        void ApplyZoom(float newZoom, Rectangle from, bool anchorRight, bool anchorBottom, Rectangle area)
        {
            zoom = WidgetSettings.ClampZoom(newZoom);
            Size size = CurrentSize(zoom);
            if (size == ClientSize) return; // same pixel size: do not redraw
            SetViewZoom(zoom);

            Rectangle r = new Rectangle(anchorRight ? from.Right - size.Width : from.Left,
                                        anchorBottom ? from.Bottom - size.Height : from.Top,
                                        size.Width, size.Height);
            r.Location = ClampLocation(r, area);
            Bounds = r;
            if (drawOwnBorder) UpdateRegion();
            if (Expanded) LayoutPanels();
            Invalidate(true);
            Update();
        }

        // ── Resizing by dragging an edge ──
        // Inside the edge band (GripBand) is a grip; near a corner (GripCorner) is a diagonal grip
        Grip HitGrip(Point p)
        {
            Size c = ClientSize;
            if (p.X < 0 || p.Y < 0 || p.X >= c.Width || p.Y >= c.Height) return new Grip(0, 0);
            int band = Ui.Px(GripBand);
            if (p.X >= band && p.X < c.Width - band && p.Y >= band && p.Y < c.Height - band) return new Grip(0, 0);
            int corner = Ui.Px(GripCorner);
            int gx = p.X < corner ? -1 : p.X >= c.Width - corner ? 1 : 0;
            int gy = p.Y < corner ? -1 : p.Y >= c.Height - corner ? 1 : 0;
            return new Grip(gx, gy);
        }

        internal bool IsResizing { get { return !resizeGrip.IsNone; } }

        internal bool TryHoverResize(Control child, Point p)
        {
            Grip grip = HitGrip(new Point(p.X + child.Left, p.Y + child.Top));
            if (grip.IsNone) return false;
            child.Cursor = GripCursor(grip);
            return true;
        }

        internal bool TryBeginResize(Control child, Point p)
        {
            Grip grip = HitGrip(new Point(p.X + child.Left, p.Y + child.Top));
            if (grip.IsNone) return false;
            BeginResize(grip);
            child.Cursor = GripCursor(grip);
            return true;
        }

        internal void ContinueResize(Point screenMouse)
        {
            ResizeTo(screenMouse);
        }

        internal void FinishResize()
        {
            EndResize();
        }

        static Cursor GripCursor(Grip g)
        {
            if (g.X == 0) return Cursors.SizeNS;
            if (g.Y == 0) return Cursors.SizeWE;
            return g.X == g.Y ? Cursors.SizeNWSE : Cursors.SizeNESW;
        }

        void BeginResize(Grip g)
        {
            resizeGrip = g;
            resizeStart = Bounds;
            resizeMouse = Control.MousePosition;
            resizeArea = Screen.FromRectangle(Bounds).WorkingArea;
            SetTip(null);
            Cursor = GripCursor(g);
        }

        // Anchors the edge opposite the grip and grows or shrinks with the mouse, keeping the aspect ratio.
        // Never grows past the screen (work area).
        void ResizeTo(Point mouse)
        {
            Grip g = resizeGrip;
            Rectangle s = resizeStart;
            float baseW = W * Ui.Scale, baseH = CurrentBaseH * Ui.Scale;
            int dx = mouse.X - resizeMouse.X, dy = mouse.Y - resizeMouse.Y;

            // For a corner grip, follow whichever direction makes it larger
            float z = 0f;
            if (g.X != 0) z = Math.Max(z, (s.Width + g.X * dx) / baseW);
            if (g.Y != 0) z = Math.Max(z, (s.Height + g.Y * dy) / baseH);

            bool anchorRight = g.X < 0;   // left grip: anchor the right edge
            bool anchorBottom = g.Y < 0;  // top grip: anchor the bottom edge (a horizontal-only grip anchors the top)
            Rectangle a = resizeArea;
            float roomW = anchorRight ? s.Right - a.Left : a.Right - s.Left;
            float roomH = anchorBottom ? s.Bottom - a.Top : a.Bottom - s.Top;
            z = Math.Min(z, Math.Min(roomW / baseW, roomH / baseH));

            ApplyZoom(z, s, anchorRight, anchorBottom, a);
        }

        void EndResize()
        {
            if (resizeGrip.IsNone) return;
            resizeGrip = new Grip(0, 0);
            settings.Zoom = zoom;
            if (Location != resizeStart.Location) closedBounds.Location = Location;
            SavePosition(); // save top-left position and size together
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) EndResize(); // the drag was interrupted (e.g. another window took the mouse)
        }

        void UpdateRegion()
        {
            using (GraphicsPath p = Ui.RoundRect(new RectangleF(0, 0, ClientSize.Width, ClientSize.Height), Z(8)))
                Region = new Region(p);
        }

        // ── Minimize to tray ──
        // Quietly hides to the tray, without a notification (balloon tip)
        void MinimizeToTray()
        {
            ShowMainView();
            hoverMin = pressMin = hoverMenu = hoverList = pressList = hoverClock = pressClock = false;
            SetTip(null);
            Cursor = Cursors.Default;
            ShowTrayIcon();
            Hide();
            settings.Minimized = true;
            settings.Save();
        }

        void ShowTrayIcon()
        {
            trayText = "";
            UpdateTrayText(DateTime.Now);
            tray.Visible = true;
        }

        void RestoreFromTray()
        {
            if (IsDisposed) return;
            startInTray = false;
            settings.Minimized = false;
            settings.Save();
            if (!Visible) Show();
            tray.Visible = false;

            // When reopened, raise it to the top and bring it to the front so it is not hidden behind other windows.
            // If it could not come to the front (blocked by Windows), remember the window that was in front,
            // and do not send the widget to the back until the user switches to another window.
            if (!TopMost)
            {
                raised = true;
                Native.SetZOrder(Handle, Native.HWND_TOPMOST);
            }
            Activate();
            IntPtr fg = Native.Foreground();
            raisedOver = fg == Handle ? IntPtr.Zero : fg;
        }

        // When ShutdownWidget.exe is run again (signal sent by the new process)
        void OnShowRequested()
        {
            Log.Write("show request from a new launch");
            RestoreFromTray();
            if (shownSignal != null)
            {
                try { shownSignal.Set(); } catch (Exception) { }
            }
        }

        // When the widget shows the alert instead, log the task state so it is clear why the alert task did not run
        static void LogTaskStateLater(string taskName)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                Log.Write("alert task state:\r\n" + Scheduler.DescribeTask(taskName));
            });
        }

        void UpdateTrayText(DateTime now)
        {
            string status;
            FirstShutdown first = FindFirst(now);
            if (first == null) status = "No shutdown today";
            else status = "Shutdown " + Ui.When(first.Target, now) +
                          " (" + Ui.TimeLeftShort(first.Target - now) + ")";

            string text = Program.AppTitle + "\n" + status;
            if (text.Length > 63) text = text.Substring(0, 63); // NotifyIcon.Text maximum length
            if (text == trayText) return;
            trayText = text;
            try { tray.Text = text; } catch (Exception) { }
        }

        // ── Mouse ──
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            // Dragging an edge: resize
            if (!resizeGrip.IsNone)
            {
                if ((e.Button & MouseButtons.Left) != 0) ResizeTo(Control.MousePosition);
                else EndResize();
                return;
            }

            // Pressing the big number area and moving more than a little moves the widget instead of clicking
            if (pressClock && (e.Button & MouseButtons.Left) != 0)
            {
                Size drag = SystemInformation.DragSize;
                if (Math.Abs(e.X - pressPoint.X) > drag.Width / 2 || Math.Abs(e.Y - pressPoint.Y) > drag.Height / 2)
                {
                    pressClock = false;
                    Invalidate();
                    StartDrag();
                    return;
                }
            }
            UpdateHover(e.Location);
        }

        // Updates highlight, cursor and tooltip depending on which button the mouse is over.
        // Over an edge, shows a resize arrow cursor
        void UpdateHover(Point p)
        {
            Grip grip = HitGrip(p);
            bool inside = ClientRectangle.Contains(p) && grip.IsNone;
            bool hl = inside && ListButtonRect.Contains(p);
            bool hm = inside && MenuRect.Contains(p);
            bool hn = inside && MinRect.Contains(p);
            bool hc = inside && ClockRect.Contains(p) && ClockClickable;
            Cursor = !grip.IsNone ? GripCursor(grip) : hl || hm || hn || hc ? Cursors.Hand : Cursors.Default;
            SetTip(hn ? "Minimize to tray (keeps shutdown active)" : hm ? "Options" : hl ? (Expanded ? "Close the list" : "Show all schedules") : hc ? ClockTip : null);
            if (hl != hoverList || hm != hoverMenu || hn != hoverMin || hc != hoverClock)
            {
                hoverList = hl;
                hoverMenu = hm;
                hoverMin = hn;
                hoverClock = hc;
                Invalidate();
            }
        }

        // When a schedule changes or the list opens or closes, what the mouse points at changes too, so recalculate
        void RefreshHover()
        {
            if (!Visible || !IsHandleCreated || menu.Visible || !resizeGrip.IsNone) return;
            if (!ClockClickable) pressClock = false;
            UpdateHover(PointToClient(Cursor.Position));
        }

        string ClockTip
        {
            get { return settings.ShowClock ? "Click to show the time left" : "Click to show the clock"; }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            SetTip(null);
            if (!resizeGrip.IsNone) return; // keep the cursor as it is while resizing
            if (hoverList || pressList || hoverMin || pressMin || hoverClock || pressClock || (hoverMenu && !menu.Visible))
            {
                hoverList = pressList = hoverMin = pressMin = hoverClock = pressClock = false;
                if (!menu.Visible) hoverMenu = false;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            Grip grip = HitGrip(e.Location);
            if (!grip.IsNone)
            {
                BeginResize(grip); // drag an edge or corner to resize
            }
            else if (ListButtonRect.Contains(e.Location))
            {
                pressList = true;
                Invalidate();
            }
            else if (MinRect.Contains(e.Location))
            {
                pressMin = true; // releasing over the button minimizes
                Invalidate();
            }
            else if (MenuRect.Contains(e.Location))
            {
                SetTip(null);
                menu.Show(this, new Point(MenuRect.Left, MenuRect.Bottom + Z(2)));
            }
            else if (ClockClickable && ClockRect.Contains(e.Location))
            {
                // Release: switch time left ↔ clock; press and drag: move the widget (OnMouseMove)
                pressClock = true;
                pressPoint = e.Location;
                Invalidate();
            }
            else
            {
                // Drag an empty area to move the widget
                StartDrag();
            }
        }

        // Moving the widget (WM_MOVING keeps it on screen)
        void StartDrag()
        {
            SetTip(null);
            Point before = Location;
            Native.BeginDrag(Handle);
            if (Location == before) return; // only clicked
            closedBounds.Location = Location; // with the list open: the closed widget comes back here
            SavePosition();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!resizeGrip.IsNone)
            {
                if (e.Button == MouseButtons.Left)
                {
                    EndResize();
                    UpdateHover(e.Location);
                }
                return;
            }
            if (e.Button == MouseButtons.Right)
            {
                SetTip(null);
                menu.Show(this, e.Location);
                return;
            }
            if (e.Button != MouseButtons.Left) return;

            if (pressList)
            {
                pressList = false;
                Invalidate();
                if (!ListButtonRect.Contains(e.Location)) return;
                if (Expanded) ShowMainView();
                else ShowScheduleList();
            }
            else if (pressMin)
            {
                pressMin = false;
                Invalidate();
                if (MinRect.Contains(e.Location)) MinimizeToTray();
            }
            else if (pressClock)
            {
                pressClock = false;
                Invalidate();
                if (ClockClickable && ClockRect.Contains(e.Location)) ToggleClockView();
            }
        }

        // Big number: current time ↔ time left (the choice is saved and kept for later schedules and runs)
        void ToggleClockView()
        {
            settings.ShowClock = !settings.ShowClock;
            settings.Save();
            SetTip(ClockTip);
            Invalidate();
        }

        void SetTip(string text)
        {
            if (text == tipText || tip == null) return;
            tipText = text;
            try { tip.SetToolTip(this, text); } catch (Exception) { }
        }

        // onTop: the message must not end up behind other windows, even if the widget itself is on the desktop or not in use
        DialogResult Ask(string text, MessageBoxButtons buttons, MessageBoxIcon icon, bool onTop = false)
        {
            // It could also be hidden while the widget is minimized to the tray or the alert popup (always on top) is open
            onTop |= !Visible || PopupOpen;
            bool before = suppressBottom, wasAsking = asking; // suppressBottom is on while the list is open: it must stay in front
            suppressBottom = asking = true;
            try
            {
                return MessageBox.Show(this, text, Program.AppTitle, buttons, icon, MessageBoxDefaultButton.Button1, onTop ? Native.MessageOnTop : 0);
            }
            finally
            {
                asking = wasAsking;
                suppressBottom = before;
                if (Visible && KeepAtBottom) Native.SetZOrder(Handle, Native.HWND_BOTTOM);
            }
        }

        // ── Menu ──
        void ToggleTopMost()
        {
            raised = false;
            TopMost = !TopMost;
            settings.TopMost = TopMost;
            settings.Save();
            if (!TopMost) Native.SetZOrder(Handle, Native.HWND_BOTTOM);
        }

        void ToggleStartup()
        {
            try
            {
                StartupEntry.Set(!StartupEntry.IsEnabled());
            }
            catch (Exception ex)
            {
                Ask("Could not change the startup setting.\n" + ex.Message, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void ResetPosition()
        {
            closedBounds.Location = DefaultLocation(new Size(Z(W), Z(H)));
            Location = ClampLocation(new Rectangle(closedBounds.Location, Size), Screen.PrimaryScreen.WorkingArea);
            SavePosition();
        }

        // Returns to the default size (factor 1), keeping the top-left corner anchored.
        void ResetSize()
        {
            Rectangle area = Screen.FromRectangle(Bounds).WorkingArea;
            ApplyZoom(Math.Min(1f, MaxZoomFor(area.Size)), Bounds, false, false, area);
            settings.Zoom = 1f;
            SavePosition(); // save position and size together
        }

        // Position of the closed widget. While the list is open, the window may have been moved up to make room
        void SavePosition()
        {
            Point p = Expanded ? closedBounds.Location : Location;
            settings.X = p.X;
            settings.Y = p.Y;
            settings.Save();
        }

        Point InitialLocation()
        {
            if (settings.HasPosition)
            {
                // If the saved position still overlaps a connected monitor, use it (pulled inside the screen); otherwise the default position
                Rectangle r = new Rectangle(settings.X, settings.Y, Width, Height);
                foreach (Screen screen in Screen.AllScreens)
                    if (screen.WorkingArea.IntersectsWith(r)) return ClampToScreen(r.Location);
            }
            return DefaultLocation(Size);
        }

        // Default position: bottom-left of the primary monitor's work area (just above the taskbar)
        Point DefaultLocation(Size size)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Point p = new Point(wa.Left + Ui.Px(EdgeGap), wa.Bottom - size.Height - Ui.Px(EdgeGap));
            return ClampLocation(new Rectangle(p, size), wa);
        }

        // Asks first, no matter how the widget is closed (menu, tray, Alt+F4, another program).
        // Only when Windows shuts down or restarts there is no question: it would hold that up.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!sessionEnding)
            {
                if (askingToClose) Native.RaiseMessage(Handle); // do not ask twice: show the open question
                if (askingToClose || !ConfirmClosing())
                {
                    e.Cancel = true;
                    return;
                }
                if (RefreshSchedulesFromDisk())
                    TurnOffOneTime(delegate(ShutdownSchedule s) { return !s.UsesTaskScheduler; }, "the widget was closed (it was handling the shutdown itself)");
            }
            base.OnFormClosing(e);
        }

        // false = keep the widget open
        bool ConfirmClosing()
        {
            string note = ClosingNote();
            if (note == "") return true;
            askingToClose = true;
            try
            {
                bool close = Ask(note + "\n\nClose the widget?", MessageBoxButtons.YesNo, MessageBoxIcon.Question, true) == DialogResult.Yes;
                Log.Write("asked before closing, answer: " + (close ? "close" : "keep open"));
                return close;
            }
            finally
            {
                askingToClose = false;
            }
        }

        // What happens to each active shutdown when the widget closes ("" = there is none).
        // Uses only what the files say: asking Task Scheduler here could delay the question.
        string ClosingNote()
        {
            bool readOk = RefreshSchedulesFromDisk();
            DateTime now = DateTime.Now, next;
            List<string> stay = new List<string>(), notes = new List<string>();
            foreach (ShutdownSchedule s in schedules)
            {
                if (!s.Enabled || !Scheduler.TryGetActiveOrUpcomingOccurrence(s, now, out next)) continue;
                if (s.UsesTaskScheduler)
                    stay.Add(Ui.When(next, now) + " (" + (s.IsOneTime ? "once" : s.FormatDays()) + ")" +
                             AlertNote(next, s.AlertEnabled ? s.LeadMinutes : 0, s.AlertTaskFailed));
                else if (s.IsOneTime)
                    notes.Add("The widget itself is running the shutdown, so closing it cancels the shutdown scheduled " + Ui.When(next, now) + ".");
                else
                    notes.Add("The widget itself runs the recurring shutdown at " + WidgetSettings.FormatClock(s.ShutdownMinutes) + " (" +
                              s.FormatDays() + "), so it does not happen while the widget is closed.");
            }
            if (stay.Count > 0)
                notes.Insert(0, (stay.Count == 1 ? "This shutdown stays" : "These shutdowns stay") + " active after the widget closes:\n• " +
                                string.Join("\n• ", stay.ToArray()));
            if (PopupOpen) notes.Add("The alert that is open now closes too.");
            if (!readOk) notes.Add("The schedule file cannot be read right now, so there may be other shutdowns that stay active.");
            return string.Join("\n\n", notes.ToArray());
        }

        static string AlertNote(DateTime target, int minutes, bool taskFailed)
        {
            if (minutes <= 0) return ", no alert";
            // Already shown, or its task starts about now
            if (WarnMarker.WasShown(target) || (!taskFailed && Scheduler.AlertIsDue(target.AddMinutes(-minutes)))) return "";
            return taskFailed ? ", but its alert will not appear (Windows refused the alert task)" : ", alert " + minutes + " min before";
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            tray.Visible = false;
            SavePosition();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Application.RemoveMessageFilter(this);
                try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch (Exception) { }
                if (showWait != null)
                {
                    showWait.Unregister(null);
                    showWait = null;
                }
                if (timer != null) timer.Dispose();
                if (tray != null)
                {
                    tray.Visible = false;
                    tray.Dispose();
                }
                if (menu != null) menu.Dispose();
                if (tip != null) tip.Dispose();
                if (trayMenu != null) trayMenu.Dispose();
                DisposeFonts();
                if (fMenu != null) fMenu.Dispose();
                if (fMenuBold != null) fMenuBold.Dispose();
            }
            base.Dispose(disposing);
        }

        // ── Drawing ──
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Background);
            DateTime now = DateTime.Now;

            if (drawOwnBorder) Ui.StrokeRound(g, Theme.Border, ClientRectangle, Z(8));

            FirstShutdown first = FindFirst(now);
            bool active = first != null;

            // Title bar: red power icon (when active) + title + menu (⋯) + minimize (–)
            Ui.DrawPowerStatusIcon(g, new RectangleF(Z(16), Z(13), Z(15), Z(15)), 1.7f * S, active);
            Ui.DrawText(g, "Auto Shutdown", fTitle, ZRect(40, 11, 180, 20), Theme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

            // Options button (⋯)
            Rectangle mr = MenuRect;
            if (hoverMenu) Ui.FillRound(g, Theme.NeutralHover, mr, Z(4));
            float dot = 3f * S, gap = 5f * S;
            float mcx = mr.Left + mr.Width / 2f, mcy = mr.Top + mr.Height / 2f;
            using (SolidBrush b = new SolidBrush(Theme.TextSecondary))
                for (int i = -1; i <= 1; i++)
                    g.FillEllipse(b, mcx + i * gap - dot / 2f, mcy - dot / 2f, dot, dot);

            // Minimize button (–)
            Rectangle nr = MinRect;
            if (hoverMin || pressMin) Ui.FillRound(g, pressMin ? Theme.NeutralPressed : Theme.NeutralHover, nr, Z(4));
            float ncx = nr.Left + nr.Width / 2f, ncy = nr.Top + nr.Height / 2f, half = 5f * S;
            using (Pen p = new Pen(Theme.TextSecondary, 1.4f * S))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                g.DrawLine(p, ncx - half, ncy, ncx + half, ncy);
            }

            // Big number: the current time with the date in the box next to it, or the time left with the current time
            bool countdown = active && !settings.ShowClock;
            string big = countdown ? Ui.Countdown(first.Target - now) : Ui.Hm(now);
            string box = countdown ? "Now " + Ui.Hm(now) : Ui.DateLabel(now);
            Rectangle clock = ClockRect;
            if (active && (hoverClock || pressClock))
                Ui.FillRound(g, pressClock ? Theme.NeutralPressed : Theme.NeutralHover, clock, Z(10));

            int boxW = Ui.MeasureText(g, box, fSide).Width, boxH = Z(28);
            Rectangle pill = new Rectangle(Z(W - 18) - boxW - Z(22), clock.Top + (clock.Height - boxH) / 2, boxW + Z(22), boxH);
            Ui.FillRound(g, Theme.DialogBackground, pill, pill.Height / 2f);
            Ui.StrokeRound(g, Theme.Border, pill, pill.Height / 2f);
            Ui.DrawText(g, box, fSide, new Rectangle(pill.Left + Z(11), pill.Top, boxW + Z(4), pill.Height), Theme.TextSecondary,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            Ui.DrawText(g, big, fBig, new Rectangle(Z(18), clock.Top, pill.Left - Z(18), clock.Height), Theme.Text,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Left);

            // Button that names the next shutdowns and opens the list of schedules
            Rectangle lr = ListButtonRect;
            Ui.FillRound(g, pressList ? Theme.NeutralPressed : hoverList || Expanded ? Theme.NeutralHover : Theme.DialogBackground, lr, Z(8));
            Ui.StrokeRound(g, Theme.Border, lr, Z(8));
            Ui.DrawCalendarGlyph(g, Theme.TextSecondary, new RectangleF(lr.Left + Z(14), lr.Top + (lr.Height - Z(14)) / 2f, Z(14), Z(14)), 1.5f * S);
            Ui.DrawText(g, active ? first.AllTimes(now) : "No shutdown today", fButton, new Rectangle(lr.Left + Z(37), lr.Top, lr.Width - Z(74), lr.Height),
                Theme.Text, TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            Ui.DrawChevron(g, Theme.TextSecondary, new PointF(lr.Right - Z(21), lr.Top + lr.Height / 2f), 0, Expanded ? -1 : 1, 5f * S, 1.8f * S);
            if (Expanded)
                using (Pen p = new Pen(Theme.Border)) g.DrawLine(p, 0, Z(H) - 1, ClientSize.Width, Z(H) - 1);
        }
    }

    // ───────────────────────── Alert popup ─────────────────────────
    sealed class WarningForm : Form
    {
        const float W = 460f, H = 236f, FooterH = 64f;

        readonly DateTime target;
        readonly ShutdownSchedule schedule; // the one that this alert is for, as it was when the alert appeared
        readonly System.Windows.Forms.Timer timer;
        readonly Button btnOk, btnCancel;
        readonly Font fTitle, fBody, fLabel, fCount, fButton, fButtonBold;
        DateTime lastCheck = DateTime.Now;
        int lastSecond = -1;
        bool finished;

        public DateTime Target
        {
            get { return target; }
        }

        public string ScheduleId
        {
            get { return schedule.Id; }
        }

        public WarningForm(DateTime target, ShutdownSchedule schedule)
        {
            this.target = target;
            this.schedule = schedule;

            Text = Program.AppTitle + " · Shutdown alert";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Theme.DialogBackground;
            ForeColor = Theme.Text;
            ClientSize = new Size(Ui.Px(W), Ui.Px(H));
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Icon = Ui.AppIcon();

            fTitle = Ui.TextFont(14f, FontStyle.Bold);
            fBody = Ui.TextFont(10f, FontStyle.Regular);
            fLabel = Ui.TextFont(10f, FontStyle.Regular);
            fCount = Ui.NumberFont(20f);
            fButton = Ui.TextFont(10f, FontStyle.Regular);
            fButtonBold = Ui.TextFont(10f, FontStyle.Bold);

            btnOk = MakeButton("OK", fButtonBold, true, Theme.OnAccent);
            btnCancel = MakeButton(schedule.IsOneTime ? "Cancel shutdown" : "Turn off schedule", fButton, false, Theme.Danger);
            int bh = Ui.Px(34);
            int by = Ui.Px(H - FooterH) + (Ui.Px(FooterH) - bh) / 2;
            btnOk.Bounds = new Rectangle(ClientSize.Width - Ui.Px(24) - Ui.Px(104), by, Ui.Px(104), bh);
            btnCancel.Bounds = new Rectangle(btnOk.Left - Ui.Px(8) - Ui.Px(150), by, Ui.Px(150), bh);
            btnOk.Click += delegate { Close(); };
            btnCancel.Click += delegate { CancelShutdown(); };
            Controls.Add(btnOk);
            Controls.Add(btnCancel);
            AcceptButton = btnOk;
            CancelButton = btnOk;

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 250;
            timer.Tick += delegate { OnTick(); };
        }

        public static Button MakeButton(string text, Font font, bool primary, Color color)
        {
            Button b = new Button();
            b.Text = text;
            b.Font = font;
            b.ForeColor = color;
            b.FlatStyle = FlatStyle.Flat;
            b.UseVisualStyleBackColor = false;
            b.Cursor = Cursors.Hand;
            if (primary)
            {
                b.BackColor = Theme.Accent;
                b.FlatAppearance.BorderSize = 0;
                b.FlatAppearance.MouseOverBackColor = Theme.AccentHover;
                b.FlatAppearance.MouseDownBackColor = Theme.AccentPressed;
            }
            else
            {
                b.BackColor = Theme.Neutral;
                b.FlatAppearance.BorderSize = 1;
                b.FlatAppearance.BorderColor = Theme.Border;
                b.FlatAppearance.MouseOverBackColor = Theme.NeutralHover;
                b.FlatAppearance.MouseDownBackColor = Theme.NeutralPressed;
            }
            return b;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.TryDarkTitleBar(Handle);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            timer.Start();
            Ui.PlayAlertSound();
            Activate();
            btnOk.Focus();
        }

        void OnTick()
        {
            if (finished) return;
            DateTime now = DateTime.Now;

            if (Math.Abs((now - lastCheck).TotalSeconds) >= 2)
            {
                lastCheck = now;
                ShutdownSchedule s;
                bool readOk = ScheduleStore.TryFindById(schedule.Id, out s);
                // Close if it was turned off, changed or skipped in the widget (decided only when the file was read),
                // or if the shutdown time is long past and the PC is still on
                if ((readOk && (s == null || !s.RunsAt(target))) || now > target.AddMinutes(3))
                {
                    finished = true;
                    Close();
                    return;
                }
            }
            if (now.Second != lastSecond)
            {
                lastSecond = now.Second;
                Invalidate();
            }
        }

        void CancelShutdown()
        {
            timer.Stop();
            string error;
            bool ok;
            Cursor = Cursors.WaitCursor;
            try
            {
                ok = StopShutdown(out error);
            }
            finally
            {
                Cursor = Cursors.Default;
            }
            if (!ok)
            {
                MessageBox.Show(this, "This did not work. The PC will still shut down at " + Ui.Hm(target) + ". Please try again.\n\n" + error,
                    Program.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                timer.Start();
                return;
            }

            finished = true;
            string msg = schedule.IsOneTime
                ? "The " + Ui.Hm(target) + " shutdown has been canceled."
                : "The " + Ui.Hm(target) + " recurring schedule has been turned off.";
            MessageBox.Show(this, msg + OtherShutdownNote(),
                Program.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }

        // Stops every shutdown at this time, not only the one that this alert is for: after "canceled", nothing may shut down the PC.
        // This schedule and one-time shutdowns for the same time are turned off, other recurring ones skip this day.
        bool StopShutdown(out string error)
        {
            List<ShutdownSchedule> list;
            error = "The schedule file could not be read.";
            return ScheduleStore.TryLoad(out list) && Scheduler.StopAt(ref list, target, schedule.Id, "from the alert", out error);
        }

        // What is still active: a recurring schedule for this time on other days, and shutdowns at other times
        string OtherShutdownNote()
        {
            List<ShutdownSchedule> list;
            if (!ScheduleStore.TryLoad(out list)) return ScheduleStore.UnreadableNote;
            DateTime now = DateTime.Now, next;
            string note = "";
            if (Scheduler.RecursAfter(list, target))
                note = "\n" + (schedule.IsOneTime ? "The" : "Another") + " recurring schedule for this time stays active for future days.";
            if (Scheduler.FindCurrentSchedule(list, now, out next) != null)
                note += "\n\nAnother shutdown is still scheduled " + Ui.When(next, now) + ".";
            return note;
        }

        string TitleText(DateTime now)
        {
            TimeSpan left = target - now;
            if (left <= TimeSpan.Zero) return "Shutting down now";
            return "Shutting down in " + Ui.Minutes((int)Math.Ceiling(left.TotalMinutes));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.DialogBackground);
            DateTime now = DateTime.Now;

            // Button area background
            int footerTop = Ui.Px(H - FooterH);
            using (SolidBrush b = new SolidBrush(Theme.Background))
                g.FillRectangle(b, 0, footerTop, ClientSize.Width, ClientSize.Height - footerTop);
            using (Pen p = new Pen(Theme.Border))
                g.DrawLine(p, 0, footerTop, ClientSize.Width, footerTop);

            Ui.DrawWarningIcon(g);

            // Title, body
            Ui.DrawText(g, TitleText(now), fTitle, Ui.Rect(80, 22, W - 104, 30), Theme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            string body = "Your PC will shut down " + Ui.When(target, now) + ".\n" +
                          "Save your open documents and work now.\n" +
                          (Config.ForceCloseApps
                              ? "Unsaved changes may be lost."
                              : "Unsaved documents may stop the shutdown.");
            Ui.DrawText(g, body, fBody, Ui.Rect(80, 58, W - 104, 68), Theme.TextSecondary,
                TextFormatFlags.Top | TextFormatFlags.Left | TextFormatFlags.WordBreak);

            // Time left
            Rectangle row = Ui.Rect(80, 130, W - 104, 34);
            const string label = "Time left";
            Ui.DrawText(g, label, fLabel, row, Theme.TextMuted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            int numberX = row.Left + Ui.MeasureText(g, label, fLabel).Width + Ui.Px(12);
            Ui.DrawText(g, Ui.Countdown(target - now), fCount,
                new Rectangle(numberX, row.Top, row.Right - numberX, row.Height), Theme.Caution,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            finished = true;
            timer.Stop();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (timer != null) timer.Dispose();
                Font[] fonts = { fTitle, fBody, fLabel, fCount, fButton, fButtonBold };
                foreach (Font f in fonts)
                    if (f != null) f.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ───────────────────────── Question: which shutdown to use? ─────────────────────────
    // Yes = the first one, No = the second one, OK = both, Cancel = nothing is changed (also Esc and closing the window)
    sealed class ChoiceForm : Form
    {
        const float W = 480f, FooterH = 64f, TextX = 80f, Side = 24f;

        readonly Font fTitle, fBody, fButton, fChoice;
        readonly Button btnCancel;
        readonly int footerTop;

        // Each choice is its name and, after a line break, what it means. both = null: this choice is not offered
        public ChoiceForm(string title, string text, string first, string second, string both, string cancel)
        {
            Text = Program.AppTitle + " · Choose a shutdown";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Theme.DialogBackground;
            ForeColor = Theme.Text;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            Icon = Ui.AppIcon();

            fTitle = Ui.TextFont(14f, FontStyle.Bold);
            fBody = Ui.TextFont(10f, FontStyle.Regular);
            fButton = Ui.TextFont(10f, FontStyle.Regular);
            fChoice = Ui.TextFont(10.5f, FontStyle.Bold);

            int y = AddText(title, fTitle, Theme.Text, Ui.Px(20)) + Ui.Px(6);
            y = Math.Max(AddText(text, fBody, Theme.TextSecondary, y), Ui.Px(64)) + Ui.Px(18);
            y = AddChoice(first, DialogResult.Yes, y) + Ui.Px(8);
            y = AddChoice(second, DialogResult.No, y);
            if (both != null) y = AddChoice(both, DialogResult.OK, y + Ui.Px(8));
            footerTop = y + Ui.Px(20);
            ClientSize = new Size(Ui.Px(W), footerTop + Ui.Px(FooterH));

            btnCancel = WarningForm.MakeButton(cancel, fButton, false, Theme.Text);
            btnCancel.DialogResult = DialogResult.Cancel;
            btnCancel.Bounds = new Rectangle(ClientSize.Width - Ui.Px(Side) - Ui.Px(120), footerTop + (Ui.Px(FooterH) - Ui.Px(34)) / 2, Ui.Px(120), Ui.Px(34));
            Controls.Add(btnCancel);
            CancelButton = btnCancel;
        }

        // Both return the bottom edge of what they added
        int AddText(string text, Font font, Color color, int y)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = font;
            l.ForeColor = color;
            l.UseMnemonic = false;
            l.AutoSize = true;
            l.MaximumSize = new Size(Ui.Px(W - TextX - Side), 0);
            l.Location = new Point(Ui.Px(TextX) - Ui.Px(3), y); // a label leaves some space on the left
            Controls.Add(l);
            return y + l.PreferredSize.Height;
        }

        int AddChoice(string text, DialogResult result, int y)
        {
            ChoiceButton b = new ChoiceButton(fChoice, fBody);
            b.Text = text;
            b.DialogResult = result;
            b.SetBounds(Ui.Px(Side), y, Ui.Px(W - 2 * Side), b.HeightFor(Ui.Px(W - 2 * Side)));
            Controls.Add(b);
            return b.Bottom;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.TryDarkTitleBar(Handle);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Ui.PlayAlertSound();
            Activate();
            btnCancel.Focus(); // Enter or Space pressed by chance must not decide
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.DialogBackground);
            using (SolidBrush b = new SolidBrush(Theme.Background))
                g.FillRectangle(b, 0, footerTop, ClientSize.Width, ClientSize.Height - footerTop);
            using (Pen p = new Pen(Theme.Border))
                g.DrawLine(p, 0, footerTop, ClientSize.Width, footerTop);
            Ui.DrawWarningIcon(g);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                foreach (Font f in new Font[] { fTitle, fBody, fButton, fChoice }) f.Dispose();
        }
    }

    // Large button with a name in bold and an explanation below it (Text = both, separated by a line break)
    sealed class ChoiceButton : Button
    {
        const float PadX = 14f, PadY = 10f;
        const TextFormatFlags Wrap = TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.Top;
        readonly Font fName, fDetail;
        bool hover, pressed;

        public ChoiceButton(Font name, Font detail)
        {
            fName = name;
            fDetail = detail;
            FlatStyle = FlatStyle.Flat;
            UseMnemonic = false;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        }

        string NamePart { get { return Text.Split('\n')[0]; } }
        string DetailPart { get { return Text.Substring(NamePart.Length).TrimStart('\n'); } }

        static int TextHeight(string text, Font font, int width)
        {
            return TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue), Wrap | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Height;
        }

        public int HeightFor(int width)
        {
            int w = width - 2 * Ui.Px(PadX);
            return 2 * Ui.Px(PadY) + TextHeight(NamePart, fName, w) + Ui.Px(2) + TextHeight(DetailPart, fDetail, w);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hover = pressed = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { pressed = true; base.OnMouseDown(e); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; base.OnMouseUp(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.DialogBackground);
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Ui.FillRound(g, pressed ? Theme.NeutralPressed : hover ? Theme.NeutralHover : Theme.Neutral, r, Ui.Px(6));
            Ui.StrokeRound(g, hover || Focused ? Theme.Accent : Theme.Border, r, Ui.Px(6));
            int x = Ui.Px(PadX), w = Width - 2 * x, y = Ui.Px(PadY), h = TextHeight(NamePart, fName, w);
            Ui.DrawText(g, NamePart, fName, new Rectangle(x, y, w, h), Theme.Text, Wrap);
            y += h + Ui.Px(2);
            Ui.DrawText(g, DetailPart, fDetail, new Rectangle(x, y, w, Height - y), Theme.TextSecondary, Wrap);
        }
    }

    // Dark custom numeric stepper: two-digit display, vertical ▲/▼ buttons on right, hover+wheel & Up/Down key support
    sealed class TimeUpDown : Control
    {
        public bool TwoDigits;
        public bool Wrap;
        public Color CornerBackColor = Theme.DialogBackground;

        decimal minimum = 0m;
        decimal maximum = 59m;
        decimal increment = 1m;
        decimal val = 0m;
        HorizontalAlignment textAlign = HorizontalAlignment.Center;
        BorderStyle borderStyle = BorderStyle.FixedSingle;

        string typingBuffer = "";
        int wheelDelta;
        bool hoverUp, hoverDown, pressUp, pressDown;
        readonly System.Windows.Forms.Timer repeatTimer;
        int repeatDir;

        public event EventHandler ValueChanged;

        public TimeUpDown()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            BackColor = Theme.Neutral;
            ForeColor = Theme.Text;
            Size = new Size(Ui.Px(76), Ui.Px(34));

            repeatTimer = new System.Windows.Forms.Timer();
            repeatTimer.Tick += OnRepeatTick;
        }

        public decimal Minimum
        {
            get { return minimum; }
            set { minimum = value; if (val < minimum) SetValue(minimum, false); }
        }

        public decimal Maximum
        {
            get { return maximum; }
            set { maximum = value; if (val > maximum) SetValue(maximum, false); }
        }

        public decimal Increment
        {
            get { return increment; }
            set { increment = value > 0m ? value : 1m; }
        }

        public decimal Value
        {
            get { return val; }
            set { SetValue(value, true); }
        }

        public HorizontalAlignment TextAlign
        {
            get { return textAlign; }
            set { textAlign = value; Invalidate(); }
        }

        public BorderStyle BorderStyle
        {
            get { return borderStyle; }
            set { borderStyle = value; Invalidate(); }
        }

        int StepperWidth { get { return Math.Max(18, Math.Min(Width / 3, (int)Math.Round(Height * 0.72))); } }
        Rectangle ValueRect { get { return new Rectangle(1, 1, Math.Max(1, Width - StepperWidth - 1), Math.Max(1, Height - 2)); } }
        Rectangle UpRect
        {
            get
            {
                int sw = StepperWidth;
                int half = Height / 2;
                return new Rectangle(Width - sw, 1, Math.Max(1, sw - 1), Math.Max(1, half - 1));
            }
        }
        Rectangle DownRect
        {
            get
            {
                int sw = StepperWidth;
                int half = Height / 2;
                return new Rectangle(Width - sw, half, Math.Max(1, sw - 1), Math.Max(1, Height - half - 1));
            }
        }

        void SetValue(decimal next, bool raiseEvent)
        {
            if (next < minimum) next = minimum;
            if (next > maximum) next = maximum;
            bool changed = next != val;
            val = next;
            typingBuffer = "";
            UpdateTextValue();
            Invalidate();
            if (changed && raiseEvent)
            {
                EventHandler h = ValueChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        void UpdateTextValue()
        {
            if (typingBuffer.Length > 0)
            {
                base.Text = typingBuffer;
                return;
            }
            base.Text = TwoDigits
                ? ((int)val).ToString("00", CultureInfo.InvariantCulture)
                : ((int)val).ToString(CultureInfo.InvariantCulture);
        }

        public void Commit()
        {
            if (typingBuffer.Length > 0)
            {
                int parsed;
                string buf = typingBuffer;
                typingBuffer = "";
                if (int.TryParse(buf, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                    SetValue(parsed, true);
                else
                    RefreshText();
            }
        }

        public void RefreshText()
        {
            typingBuffer = "";
            UpdateTextValue();
            Invalidate();
        }

        public void Select(int start, int length)
        {
            typingBuffer = "";
            Invalidate();
        }

        public void UpButton()
        {
            if (!Enabled) return;
            Commit();
            if (Wrap && val >= maximum) SetValue(minimum, true);
            else SetValue(val + increment, true);
        }

        public void DownButton()
        {
            if (!Enabled) return;
            Commit();
            if (Wrap && val <= minimum) SetValue(maximum - (maximum - minimum) % increment, true);
            else SetValue(val - increment, true);
        }

        public void HandleWheel(int delta)
        {
            if (!Enabled || delta == 0) return;
            if ((Control.ModifierKeys & (Keys.Shift | Keys.Alt)) != 0 || Control.MouseButtons != MouseButtons.None)
                return;
            int notch = SystemInformation.MouseWheelScrollDelta;
            if (notch <= 0) notch = 120;
            if ((wheelDelta > 0 && delta < 0) || (wheelDelta < 0 && delta > 0))
                wheelDelta = 0;
            wheelDelta += delta;
            while (wheelDelta >= notch)
            {
                UpButton();
                wheelDelta -= notch;
            }
            while (wheelDelta <= -notch)
            {
                DownButton();
                wheelDelta += notch;
            }
        }

        void OnRepeatTick(object sender, EventArgs e)
        {
            repeatTimer.Interval = 75;
            if (repeatDir > 0) UpButton();
            else if (repeatDir < 0) DownButton();
            else repeatTimer.Stop();
        }

        void StopRepeat()
        {
            repeatDir = 0;
            repeatTimer.Stop();
        }

        protected override bool IsInputKey(Keys keyData)
        {
            Keys k = keyData & Keys.KeyCode;
            if (k == Keys.Up || k == Keys.Down) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!Enabled) return;
            if (e.KeyCode == Keys.Up)
            {
                UpButton();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Down)
            {
                DownButton();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Back)
            {
                if (typingBuffer.Length > 0)
                    typingBuffer = typingBuffer.Substring(0, typingBuffer.Length - 1);
                UpdateTextValue();
                Invalidate();
                e.Handled = true;
            }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (!Enabled) return;
            if (char.IsDigit(e.KeyChar))
            {
                int maxLen = ((int)maximum).ToString(CultureInfo.InvariantCulture).Length;
                if (maxLen < 2) maxLen = 2;
                if (typingBuffer.Length >= maxLen) typingBuffer = "";
                typingBuffer += e.KeyChar;
                int parsed;
                if (int.TryParse(typingBuffer, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                {
                    if (parsed >= minimum && parsed <= maximum)
                    {
                        bool changed = parsed != val;
                        val = parsed;
                        UpdateTextValue();
                        Invalidate();
                        if (changed)
                        {
                            EventHandler h = ValueChanged;
                            if (h != null) h(this, EventArgs.Empty);
                        }
                    }
                    else if (parsed > maximum)
                    {
                        // Start fresh with the typed digit if the combined 2-digit number exceeds Maximum
                        int single = e.KeyChar - '0';
                        typingBuffer = e.KeyChar.ToString();
                        if (single >= minimum && single <= maximum)
                        {
                            bool changed = single != val;
                            val = single;
                            UpdateTextValue();
                            Invalidate();
                            if (changed)
                            {
                                EventHandler h = ValueChanged;
                                if (h != null) h(this, EventArgs.Empty);
                            }
                        }
                    }
                }
                e.Handled = true;
            }
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            typingBuffer = "";
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            StopRepeat();
            Commit();
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!Enabled) return;
            bool hu = UpRect.Contains(e.Location);
            bool hd = !hu && DownRect.Contains(e.Location);
            Cursor = (hu || hd) ? Cursors.Hand : Cursors.IBeam;
            if (hu != hoverUp || hd != hoverDown)
            {
                hoverUp = hu;
                hoverDown = hd;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            StopRepeat();
            hoverUp = hoverDown = pressUp = pressDown = false;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!Enabled || e.Button != MouseButtons.Left) return;
            Focus();
            if (UpRect.Contains(e.Location))
            {
                pressUp = true;
                UpButton();
                repeatDir = 1;
                repeatTimer.Interval = 400;
                repeatTimer.Start();
                Invalidate();
            }
            else if (DownRect.Contains(e.Location))
            {
                pressDown = true;
                DownButton();
                repeatDir = -1;
                repeatTimer.Interval = 400;
                repeatTimer.Start();
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            StopRepeat();
            if (pressUp || pressDown)
            {
                pressUp = pressDown = false;
                Invalidate();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            HandledMouseEventArgs hme = e as HandledMouseEventArgs;
            if (hme != null)
            {
                if (hme.Handled) return;
                hme.Handled = true;
            }
            HandleWheel(e.Delta);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(CornerBackColor);

            Rectangle full = new Rectangle(0, 0, Width, Height);
            float rad = Math.Max(4f, Math.Min(Ui.Px(7), Height * 0.20f));
            Color bg = Enabled ? BackColor : Theme.Background;
            Color border = (Enabled && Focused) ? Theme.Accent : Theme.Border;

            Rectangle ur = UpRect;
            Rectangle dr = DownRect;
            GraphicsState st = g.Save();
            using (GraphicsPath clip = Ui.RoundRect(full, rad))
            {
                g.SetClip(clip);
                using (SolidBrush bgb = new SolidBrush(bg))
                    g.FillRectangle(bgb, full);
                if (Enabled)
                {
                    if (pressUp || hoverUp)
                        using (SolidBrush b = new SolidBrush(pressUp ? Theme.NeutralPressed : Theme.NeutralHover))
                            g.FillRectangle(b, ur);
                    if (pressDown || hoverDown)
                        using (SolidBrush b = new SolidBrush(pressDown ? Theme.NeutralPressed : Theme.NeutralHover))
                            g.FillRectangle(b, dr);
                }
            }
            g.Restore(st);

            // Dividers for right-side vertical ▲/▼ stepper column
            int divX = Width - StepperWidth;
            int midY = Height / 2;
            using (Pen p = new Pen(Theme.Border))
            {
                g.DrawLine(p, divX, 2, divX, Height - 3);
                g.DrawLine(p, divX, midY, Width - 2, midY);
            }

            // Draw ▲ and ▼ triangles
            float cx = divX + (Width - divX) / 2f;
            float triW = Math.Max(3.5f, Height * 0.13f);
            float triH = Math.Max(2.5f, Height * 0.095f);
            Color upCol = !Enabled ? Theme.Border : (pressUp || hoverUp ? Theme.Accent : Theme.TextSecondary);
            Color dnCol = !Enabled ? Theme.Border : (pressDown || hoverDown ? Theme.Accent : Theme.TextSecondary);

            float ucy = ur.Top + ur.Height / 2f;
            PointF[] upTri = new PointF[]
            {
                new PointF(cx, ucy - triH * 0.6f),
                new PointF(cx - triW, ucy + triH * 0.65f),
                new PointF(cx + triW, ucy + triH * 0.65f)
            };
            using (SolidBrush b = new SolidBrush(upCol)) g.FillPolygon(b, upTri);

            float dcy = dr.Top + dr.Height / 2f;
            PointF[] dnTri = new PointF[]
            {
                new PointF(cx - triW, dcy - triH * 0.65f),
                new PointF(cx + triW, dcy - triH * 0.65f),
                new PointF(cx, dcy + triH * 0.6f)
            };
            using (SolidBrush b = new SolidBrush(dnCol)) g.FillPolygon(b, dnTri);

            // Outer rounded border
            Ui.StrokeRound(g, border, full, rad);

            // Value text centered in left area
            string display = typingBuffer.Length > 0
                ? typingBuffer
                : (TwoDigits ? ((int)val).ToString("00", CultureInfo.InvariantCulture) : ((int)val).ToString(CultureInfo.InvariantCulture));
            Ui.DrawText(g, display, Font, ValueRect, Enabled ? ForeColor : Theme.TextMuted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && repeatTimer != null)
            {
                repeatTimer.Stop();
                repeatTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ───────────────────────── Schedules list view ─────────────────────────
    sealed class ScheduleListPanel : Panel
    {
        const float FooterH = 62f, CardPadX = 16f, CardH = 100f, CardGap = 10f;

        static readonly string[] MiniDayLabels = { "M", "T", "W", "T", "F", "S", "S" };
        static readonly int[] MiniDayBits = { 1, 2, 3, 4, 5, 6, 0 };

        Font fChip, fTime, fSub, fLink, fButton, fEmptyTitle, fEmptyBody;
        float zoom = 1f;
        List<ShutdownSchedule> schedules = new List<ShutdownSchedule>();
        int scrollY;
        int maxScrollY;

        bool hoverAdd, pressAdd;
        int hoverCard = -1, pressCard = -1;
        int hoverEdit = -1, pressEdit = -1;
        int hoverToggle = -1;
        int hoverDelete = -1, pressDelete = -1;
        int hoverSkip = -1, pressSkip = -1;
        DateTime skipRun; // the one of hoverSkip or pressSkip

        public event EventHandler AddClicked;
        public event EventHandler<ScheduleEventArgs> EditRequested;
        public event EventHandler<ScheduleEventArgs> ToggleRequested;
        public event EventHandler<ScheduleEventArgs> SkipRequested;
        public event EventHandler<ScheduleEventArgs> DeleteRequested;

        float S { get { return zoom * Ui.Scale; } }
        int Z(float v) { return (int)Math.Round(v * S); }

        public ScheduleListPanel()
        {
            BackColor = Theme.Background;
            ForeColor = Theme.Text;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            CreateFonts();
        }

        void CreateFonts()
        {
            DisposeFonts();
            fChip = Ui.TextFont(8.2f * zoom, FontStyle.Bold);
            fTime = Ui.NumberFont(21f * zoom);
            fSub = Ui.TextFont(11f * zoom, FontStyle.Bold);
            fLink = Ui.TextFont(9.5f * zoom, FontStyle.Bold);
            fButton = Ui.TextFont(10f * zoom, FontStyle.Bold);
            fEmptyTitle = Ui.TextFont(11f * zoom, FontStyle.Bold);
            fEmptyBody = Ui.TextFont(9.5f * zoom, FontStyle.Regular);
        }

        void DisposeFonts()
        {
            Font[] fonts = { fChip, fTime, fSub, fLink, fButton, fEmptyTitle, fEmptyBody };
            foreach (Font f in fonts)
                if (f != null) f.Dispose();
            fChip = fTime = fSub = fLink = fButton = fEmptyTitle = fEmptyBody = null;
        }

        public void SetZoom(float newZoom)
        {
            newZoom = WidgetSettings.ClampZoom(newZoom);
            if (Math.Abs(zoom - newZoom) < 0.001f) return;
            zoom = newZoom;
            CreateFonts();
            RecalcScroll();
            Invalidate();
        }

        public void SetSchedules(List<ShutdownSchedule> list)
        {
            schedules = list != null ? new List<ShutdownSchedule>(list) : new List<ShutdownSchedule>();
            RecalcScroll();
            Invalidate();
        }

        Rectangle BodyRect { get { return new Rectangle(0, 0, ClientSize.Width, Math.Max(0, ClientSize.Height - Z(FooterH))); } }
        Rectangle AddButtonRect { get { return new Rectangle(Z(16), ClientSize.Height - Z(FooterH) + Z(10), ClientSize.Width - Z(32), Z(42)); } }

        Rectangle CardRect(int index)
        {
            int top = Z(CardGap) + index * Z(CardH + CardGap) - scrollY;
            return new Rectangle(Z(CardPadX), top, ClientSize.Width - Z(CardPadX * 2f), Z(CardH));
        }

        // Right-aligned row inside each card: [Toggle Switch] [Pencil Edit] [Trash Delete]
        Rectangle DeleteRectFor(Rectangle card)
        {
            int sz = Z(28);
            return new Rectangle(card.Right - Z(12) - sz, card.Top + (card.Height - sz) / 2, sz, sz);
        }

        Rectangle EditRectFor(Rectangle card)
        {
            Rectangle dr = DeleteRectFor(card);
            int sz = Z(28);
            return new Rectangle(dr.Left - Z(6) - sz, card.Top + (card.Height - sz) / 2, sz, sz);
        }

        Rectangle ToggleRectFor(Rectangle card)
        {
            Rectangle er = EditRectFor(card);
            int tw = Z(44), th = Z(24);
            return new Rectangle(er.Left - Z(8) - tw, card.Top + (card.Height - th) / 2, tw, th);
        }

        // Below them, for a recurring schedule that runs today: "Skip today", or "Undo" after it. later: above them, "Undo" for the
        // next day after it that is skipped. run: the run that it is about. Empty = there is no such link
        Rectangle SkipRectFor(int index, bool later, out DateTime run)
        {
            ShutdownSchedule s = schedules[index];
            DateTime now = DateTime.Now, today = Scheduler.RunToSkip(s, now);
            run = !later ? today : Scheduler.SkippedRuns(s, now).Find(delegate(DateTime r) { return r != today; });
            if (run == DateTime.MinValue) return Rectangle.Empty;
            Rectangle card = CardRect(index);
            int w = Z(s.IsSkipped(run) ? 44 : run.Date == now.Date ? 80 : 106);
            return new Rectangle(card.Right - Z(8) - w, later ? card.Top + Z(6) : card.Bottom - Z(28), w, Z(22));
        }

        // The run whose "Skip" or "Undo" is at this point (MinValue = none)
        DateTime SkipRunAt(int index, Point p)
        {
            DateTime run;
            return SkipRectFor(index, false, out run).Contains(p) || SkipRectFor(index, true, out run).Contains(p) ? run : DateTime.MinValue;
        }

        void RecalcScroll()
        {
            int contentH = schedules.Count == 0
                ? 0
                : Z(CardGap) + schedules.Count * Z(CardH + CardGap);
            int viewH = BodyRect.Height;
            maxScrollY = Math.Max(0, contentH - viewH);
            if (scrollY > maxScrollY) scrollY = maxScrollY;
            if (scrollY < 0) scrollY = 0;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            RecalcScroll();
        }

        public void HandleWheel(int delta)
        {
            if (maxScrollY <= 0 || delta == 0) return;
            int step = Z(36);
            scrollY -= (delta > 0 ? step : -step);
            if (scrollY < 0) scrollY = 0;
            if (scrollY > maxScrollY) scrollY = maxScrollY;
            UpdateHover(PointToClient(Cursor.Position));
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            HandleWheel(e.Delta);
        }

        void UpdateHover(Point p)
        {
            bool ha = AddButtonRect.Contains(p);
            int hc = -1, he = -1, ht = -1, hd = -1, hk = -1;
            DateTime run = DateTime.MinValue;
            if (BodyRect.Contains(p))
            {
                for (int i = 0; i < schedules.Count; i++)
                {
                    Rectangle cr = CardRect(i);
                    if (cr.Contains(p))
                    {
                        hc = i;
                        if (EditRectFor(cr).Contains(p)) he = i;
                        else if (DeleteRectFor(cr).Contains(p)) hd = i;
                        else if (ToggleRectFor(cr).Contains(p)) ht = i;
                        else if ((run = SkipRunAt(i, p)) != DateTime.MinValue) hk = i;
                        break;
                    }
                }
            }
            Cursor = (ha || hc >= 0) ? Cursors.Hand : Cursors.Default;
            if (ha != hoverAdd || hc != hoverCard || he != hoverEdit || ht != hoverToggle || hd != hoverDelete || hk != hoverSkip || (hk >= 0 && run != skipRun))
            {
                hoverAdd = ha;
                hoverCard = hc;
                hoverEdit = he;
                hoverToggle = ht;
                hoverDelete = hd;
                hoverSkip = hk;
                if (hk >= 0) skipRun = run;
                Invalidate();
            }
        }

        void ClearHoverState()
        {
            if (hoverAdd || hoverCard >= 0)
            {
                hoverAdd = false;
                hoverCard = hoverEdit = hoverToggle = hoverDelete = hoverSkip = -1;
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            WidgetForm wf = FindForm() as WidgetForm;
            if (wf != null)
            {
                if (wf.IsResizing)
                {
                    if ((e.Button & MouseButtons.Left) != 0) wf.ContinueResize(Control.MousePosition);
                    else wf.FinishResize();
                    return;
                }
                if (wf.TryHoverResize(this, e.Location))
                {
                    ClearHoverState();
                    return;
                }
            }
            UpdateHover(e.Location);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            WidgetForm wf = FindForm() as WidgetForm;
            if (wf != null && wf.IsResizing) return;
            hoverAdd = pressAdd = false;
            hoverCard = pressCard = hoverEdit = pressEdit = hoverToggle = hoverDelete = pressDelete = hoverSkip = pressSkip = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            WidgetForm wf = FindForm() as WidgetForm;
            if (!Capture && wf != null) wf.FinishResize();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            WidgetForm wf = FindForm() as WidgetForm;
            if (wf != null && wf.TryBeginResize(this, e.Location))
                return;
            if (AddButtonRect.Contains(e.Location))
            {
                pressAdd = true;
                Invalidate();
            }
            else if (BodyRect.Contains(e.Location))
            {
                for (int i = 0; i < schedules.Count; i++)
                {
                    Rectangle cr = CardRect(i);
                    if (cr.Contains(e.Location))
                    {
                        if (EditRectFor(cr).Contains(e.Location))
                        {
                            pressEdit = i;
                            Invalidate();
                        }
                        else if (DeleteRectFor(cr).Contains(e.Location))
                        {
                            pressDelete = i;
                            Invalidate();
                        }
                        else if (ToggleRectFor(cr).Contains(e.Location))
                        {
                            EventHandler<ScheduleEventArgs> h = ToggleRequested;
                            if (h != null) h(this, new ScheduleEventArgs(schedules[i]));
                        }
                        else if (SkipRunAt(i, e.Location) != DateTime.MinValue)
                        {
                            pressSkip = i;
                            skipRun = SkipRunAt(i, e.Location);
                            Invalidate();
                        }
                        else
                        {
                            pressCard = i;
                            Invalidate();
                        }
                        break;
                    }
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            WidgetForm wf = FindForm() as WidgetForm;
            if (wf != null && wf.IsResizing)
            {
                if (e.Button == MouseButtons.Left)
                {
                    wf.FinishResize();
                    UpdateHover(e.Location);
                }
                return;
            }
            if (e.Button != MouseButtons.Left) return;

            if (pressAdd)
            {
                pressAdd = false;
                Invalidate();
                if (AddButtonRect.Contains(e.Location))
                {
                    EventHandler h = AddClicked;
                    if (h != null) h(this, EventArgs.Empty);
                }
            }
            else if (pressEdit >= 0)
            {
                int idx = pressEdit;
                pressEdit = -1;
                Invalidate();
                if (idx < schedules.Count && BodyRect.Contains(e.Location) && EditRectFor(CardRect(idx)).Contains(e.Location))
                {
                    EventHandler<ScheduleEventArgs> h = EditRequested;
                    if (h != null) h(this, new ScheduleEventArgs(schedules[idx]));
                }
            }
            else if (pressDelete >= 0)
            {
                int idx = pressDelete;
                pressDelete = -1;
                Invalidate();
                if (idx < schedules.Count && BodyRect.Contains(e.Location) && DeleteRectFor(CardRect(idx)).Contains(e.Location))
                {
                    EventHandler<ScheduleEventArgs> h = DeleteRequested;
                    if (h != null) h(this, new ScheduleEventArgs(schedules[idx]));
                }
            }
            else if (pressSkip >= 0)
            {
                int idx = pressSkip;
                pressSkip = -1;
                Invalidate();
                if (idx < schedules.Count && BodyRect.Contains(e.Location) && SkipRunAt(idx, e.Location) == skipRun)
                {
                    EventHandler<ScheduleEventArgs> h = SkipRequested;
                    if (h != null) h(this, new ScheduleEventArgs(schedules[idx], skipRun));
                }
            }
            else if (pressCard >= 0)
            {
                int idx = pressCard;
                pressCard = -1;
                Invalidate();
                if (idx < schedules.Count && BodyRect.Contains(e.Location) &&
                    CardRect(idx).Contains(e.Location) &&
                    !ToggleRectFor(CardRect(idx)).Contains(e.Location) &&
                    !DeleteRectFor(CardRect(idx)).Contains(e.Location) &&
                    !EditRectFor(CardRect(idx)).Contains(e.Location) &&
                    SkipRunAt(idx, e.Location) == DateTime.MinValue)
                {
                    EventHandler<ScheduleEventArgs> h = EditRequested;
                    if (h != null) h(this, new ScheduleEventArgs(schedules[idx]));
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Background);

            int footerTop = ClientSize.Height - Z(FooterH);
            DateTime now = DateTime.Now;

            // Body (clipped to BodyRect, so that scrolled cards never cover the button)
            GraphicsState state = g.Save();
            g.SetClip(BodyRect);

            if (schedules.Count == 0)
            {
                int cy = BodyRect.Height / 2;
                float iconS = Z(32);
                Ui.DrawClockGlyph(g, Theme.TextMuted, new RectangleF((ClientSize.Width - iconS) / 2f, cy - Z(48), iconS, iconS), 1.8f * S);
                Ui.DrawText(g, "No schedules yet", fEmptyTitle,
                    new Rectangle(Z(24), cy - Z(6), ClientSize.Width - Z(48), Z(24)),
                    Theme.TextSecondary, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                Ui.DrawText(g, "Click Add schedule below to shut down once or on selected days.", fEmptyBody,
                    new Rectangle(Z(28), cy + Z(22), ClientSize.Width - Z(56), Z(44)),
                    Theme.TextMuted, TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.WordBreak);
            }
            else
            {
                for (int i = 0; i < schedules.Count; i++)
                {
                    Rectangle cr = CardRect(i);
                    if (cr.Bottom <= 0 || cr.Top >= footerTop) continue;
                    ShutdownSchedule s = schedules[i];
                    bool isHover = hoverCard == i && hoverEdit != i && hoverToggle != i && hoverDelete != i && hoverSkip != i;
                    bool isPress = pressCard == i;

                    Color cardFill;
                    if (s.Enabled)
                        cardFill = isPress ? Theme.NeutralPressed : isHover ? Theme.NeutralHover : Theme.DialogBackground;
                    else
                        cardFill = isPress ? Theme.NeutralPressed : isHover ? Theme.Neutral : Color.FromArgb(0x1D, 0x21, 0x28);

                    Ui.FillRound(g, cardFill, cr, Z(10));
                    Ui.StrokeRound(g, s.Enabled ? Color.FromArgb(0x45, 0x62, 0x73) : Theme.Border, cr, Z(10));

                    // Subtle left accent bar on active schedules
                    if (s.Enabled)
                    {
                        Rectangle bar = new Rectangle(cr.Left + Z(2), cr.Top + Z(14), Z(3), cr.Height - Z(28));
                        Ui.FillRound(g, Theme.Accent, bar, Math.Max(1f, 1.5f * S));
                    }

                    Rectangle tr = ToggleRectFor(cr);
                    Rectangle er = EditRectFor(cr);
                    Rectangle dr = DeleteRectFor(cr);
                    int textX = cr.Left + Z(14);
                    int textW = Math.Max(Z(60), tr.Left - textX - Z(8));

                    // Top row: Large time (sized to font height so digits never clip at the bottom)
                    string timeStr = WidgetSettings.FormatClock(s.ShutdownMinutes);
                    int timeH = Math.Max(Z(38), fTime.Height + Z(2));
                    Ui.DrawText(g, timeStr, fTime,
                        new Rectangle(textX - Z(1), cr.Top + Z(5), textW, timeH),
                        s.Enabled ? Theme.Text : Theme.TextMuted,
                        TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Left);

                    // Middle row: the seven days (M T W T F S S), or the day of a one-time shutdown and "Runs once"
                    int chipX = textX, chipY = cr.Top + Z(48);
                    if (s.IsOneTime)
                    {
                        if (s.Target > now) chipX = DrawChip(g, Ui.Capital(Ui.DayWord(s.Target, now)), chipX, chipY, 0, s.Enabled, s.Enabled) + Z(4);
                        DrawChip(g, "Runs once", chipX, chipY, 0, false, s.Enabled);
                    }
                    else
                    {
                        for (int d = 0; d < 7; d++)
                            chipX = DrawChip(g, MiniDayLabels[d], chipX, chipY, Z(21), (s.DaysMask & (1 << MiniDayBits[d])) != 0, s.Enabled) + Z(3);
                    }

                    // Bottom row: Compact alert info
                    string alertInfo = Ui.AlertBeforeTag(s.AlertEnabled, s.LeadMinutes);
                    Ui.DrawText(g, alertInfo, fSub,
                        new Rectangle(textX, cr.Bottom - Z(28), textW, Z(22)),
                        s.Enabled ? Theme.TextSecondary : Theme.TextMuted,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

                    // "Skip today", or "Skipped today" and "Undo". Above it, the same for a later day
                    foreach (bool later in new bool[] { false, true })
                    {
                        DateTime run;
                        Rectangle kr = SkipRectFor(i, later, out run);
                        if (kr.IsEmpty) continue;
                        bool skipped = s.IsSkipped(run), hover = hoverSkip == i && skipRun == run;
                        if (hover) Ui.FillRound(g, pressSkip == i ? Theme.NeutralPressed : Theme.NeutralHover, kr, Z(4));
                        Ui.DrawText(g, skipped ? "Undo" : "Skip " + Ui.DayWord(run, now), fLink, kr, skipped ? Theme.Accent : Theme.Danger,
                            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
                        if (!skipped) continue;
                        int more = later ? Scheduler.SkippedRuns(s, run).Count : 0;
                        Ui.DrawText(g, "Skipped " + Ui.DayWord(run, now) + (more > 0 ? " +" + more : ""), fLink,
                            new Rectangle(kr.Left - Z(170), kr.Top, Z(166), kr.Height), Theme.TextMuted,
                            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
                    }

                    // Right controls: [Toggle Switch] [Pencil Edit] [Trash Delete]
                    Color editBg = pressEdit == i ? Theme.NeutralPressed : hoverEdit == i ? Theme.NeutralHover : Theme.Neutral;
                    Ui.FillRound(g, editBg, er, Z(6));
                    Ui.StrokeRound(g, hoverEdit == i ? Theme.Accent : Theme.Border, er, Z(6));
                    float es = Z(13);
                    Ui.DrawPencilGlyph(g, hoverEdit == i ? Theme.Text : Theme.TextSecondary,
                        new RectangleF(er.Left + (er.Width - es) / 2f, er.Top + (er.Height - es) / 2f, es, es), 1.4f * S);

                    Color delBg = pressDelete == i ? Theme.DangerBgPressed : hoverDelete == i ? Theme.DangerBg : Theme.Neutral;
                    Ui.FillRound(g, delBg, dr, Z(6));
                    Ui.StrokeRound(g, hoverDelete == i ? Theme.DangerBorder : Theme.Border, dr, Z(6));
                    float ds = Z(13);
                    Ui.DrawTrashGlyph(g, (hoverDelete == i || pressDelete == i) ? Theme.Danger : Theme.TextMuted,
                        new RectangleF(dr.Left + (dr.Width - ds) / 2f, dr.Top + (dr.Height - ds) / 2f, ds, ds), 1.4f * S);

                    Ui.DrawToggleSwitch(g, tr, s.Enabled, hoverToggle == i);
                }

                // Subtle scrollbar indicator when scrollable
                if (maxScrollY > 0)
                {
                    int trackH = BodyRect.Height - Z(12);
                    int thumbH = Math.Max(Z(24), trackH * BodyRect.Height / (BodyRect.Height + maxScrollY));
                    int thumbY = Z(6) + (trackH - thumbH) * scrollY / maxScrollY;
                    Ui.FillRound(g, Theme.Border, new Rectangle(ClientSize.Width - Z(6), thumbY, Z(3), thumbH), Math.Max(1f, 1.5f * S));
                }
            }

            g.Restore(state);

            // Footer with full-width Add schedule button
            using (SolidBrush b = new SolidBrush(Theme.Background))
                g.FillRectangle(b, 0, footerTop, ClientSize.Width, ClientSize.Height - footerTop);
            using (Pen p = new Pen(Theme.Border))
                g.DrawLine(p, 0, footerTop, ClientSize.Width, footerTop);

            Rectangle ar = AddButtonRect;
            Color addFill = pressAdd ? Theme.AccentPressed : hoverAdd ? Theme.AccentHover : Theme.Accent;
            Ui.FillRound(g, addFill, ar, Z(8));

            const string addLabel = "Add schedule";
            Size ts = Ui.MeasureText(g, addLabel, fButton);
            int glyph = Z(12), gap = Z(8);
            int x0 = ar.Left + (ar.Width - (glyph + gap + ts.Width)) / 2;
            Ui.DrawPlusGlyph(g, Theme.OnAccent, new RectangleF(x0, ar.Top + (ar.Height - glyph) / 2f, glyph, glyph), 1.8f * S);
            Ui.DrawText(g, addLabel, fButton, new Rectangle(x0 + glyph + gap, ar.Top, ts.Width + Z(4), ar.Height),
                Theme.OnAccent, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        }

        // Small tag on a card. width: 0 = as wide as the text needs. Returns its right edge
        int DrawChip(Graphics g, string text, int x, int y, int width, bool lit, bool enabled)
        {
            bool isDay = width > 0; // days that are not chosen are darker
            if (!isDay) width = Ui.MeasureText(g, text, fChip).Width + Z(14);
            Rectangle r = new Rectangle(x, y, width, Z(18));
            Ui.FillRound(g, lit && enabled ? Color.FromArgb(0x1D, 0x37, 0x4A) : lit || !isDay ? Theme.Neutral : Color.FromArgb(0x1B, 0x1F, 0x27), r, Z(4));
            if (lit && enabled) Ui.StrokeRound(g, Color.FromArgb(0x3B, 0x76, 0x99), r, Z(4));
            Ui.DrawText(g, text, fChip, r, lit && enabled ? Theme.Accent : lit || !isDay ? Theme.TextSecondary : Color.FromArgb(0x64, 0x70, 0x82),
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            return r.Right;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeFonts();
            base.Dispose(disposing);
        }
    }

    sealed class ScheduleEventArgs : EventArgs
    {
        public readonly ShutdownSchedule Schedule;
        public readonly DateTime Run; // the run to skip or to bring back
        public ScheduleEventArgs(ShutdownSchedule schedule, DateTime run = default(DateTime))
        {
            Schedule = schedule;
            Run = run;
        }
    }

    // ───────────────────────── Schedule add / edit view ─────────────────────────
    sealed class ScheduleEditorPanel : Panel
    {
        const float BaseW = 360f, HeaderH = 48f, FooterH = 62f;

        static readonly string[] DayLabels = { "Mo", "Tu", "We", "Th", "Fr", "Sa", "Su" };
        static readonly int[] DayBits = { 1, 2, 3, 4, 5, 6, 0 };
        static readonly string[] PresetLabels = { "Custom", "Weekdays", "Weekends", "Every day" };
        static readonly int[] PresetMasks = { 0, ShutdownSchedule.MaskWeekdays, ShutdownSchedule.MaskWeekends, ShutdownSchedule.MaskEveryDay };

        Font fHeader, fSection, fInputBig, fPreset, fDay, fSub, fCaption, fButton;
        float zoom = 1f;
        readonly TimeUpDown numShutHour, numShutMin, numAlertLeadMin;

        ShutdownSchedule editing;  // null = a new one
        bool oneTime;              // it runs once, otherwise on the chosen days
        DateTime day;              // a one-time shutdown: the day on which it runs
        string shownWarning, shownDay; // what was painted last: both can change as time goes by
        readonly CalendarView calendar;
        int daysMask = ShutdownSchedule.MaskEveryDay;
        bool customMode;
        bool alertEnabled = true;

        bool hoverBack, pressBack;
        bool hoverDelete, pressDelete;
        bool hoverSave, pressSave;
        bool hoverAlertToggle;
        bool hoverDate;
        int hoverKind = -1;
        int hoverPreset = -1;
        int hoverDay = -1;

        public event EventHandler CancelClicked;
        public event EventHandler<ScheduleEventArgs> SaveRequested;
        public event EventHandler<ScheduleEventArgs> DeleteRequested;

        float S { get { return zoom * Ui.Scale; } }
        int Z(float v) { return (int)Math.Round(v * S); }
        Rectangle ZRect(float x, float y, float w, float h) { return new Rectangle(Z(x), Z(y), Z(w), Z(h)); }

        public ScheduleEditorPanel()
        {
            BackColor = Theme.Background;
            ForeColor = Theme.Text;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

            CreateFonts();

            // The alert minutes are aligned under the shutdown minutes
            numShutHour = MakeBox(0, 23, fInputBig, 166, 70, 76, 34, true, true);
            numShutMin = MakeBox(0, 59, fInputBig, 256, 70, 76, 34, true, true);
            numAlertLeadMin = MakeBox(0, WidgetSettings.MaxAlertMinutes, fInputBig, 256, 112, 76, 34, false, false);

            numShutHour.ValueChanged += delegate { Invalidate(); };
            numShutMin.ValueChanged += delegate { Invalidate(); };
            numAlertLeadMin.ValueChanged += delegate { Invalidate(); };

            numShutHour.TabIndex = 0;
            numShutMin.TabIndex = 1;
            numAlertLeadMin.TabIndex = 2;

            calendar = new CalendarView();
            calendar.Visible = false;
            calendar.Bounds = CardRect;
            calendar.DayChosen += delegate
            {
                day = calendar.Day;
                CloseCalendar();
            };
            Controls.Add(calendar);
        }

        void CreateFonts()
        {
            DisposeFonts();
            fHeader = Ui.TextFont(12f * zoom, FontStyle.Bold);
            fSection = Ui.TextFont(9.5f * zoom, FontStyle.Bold);
            fInputBig = Ui.NumberFont(14f * zoom);
            fPreset = Ui.TextFont(8.8f * zoom, FontStyle.Bold);
            fDay = Ui.TextFont(9f * zoom, FontStyle.Bold);
            fSub = Ui.TextFont(9f * zoom, FontStyle.Regular);
            fCaption = Ui.TextFont(11f * zoom, FontStyle.Bold);
            fButton = Ui.TextFont(10f * zoom, FontStyle.Bold);
        }

        void DisposeFonts()
        {
            Font[] fonts = { fHeader, fSection, fInputBig, fPreset, fDay, fSub, fCaption, fButton };
            foreach (Font f in fonts)
                if (f != null) f.Dispose();
            fHeader = fSection = fInputBig = fPreset = fDay = fSub = fCaption = fButton = null;
        }

        void LayoutControls()
        {
            if (numShutHour == null) return;
            numShutHour.Font = fInputBig;
            numShutMin.Font = fInputBig;
            numAlertLeadMin.Font = fInputBig;
            numShutHour.Bounds = ZRect(166, 70, 76, 34);
            numShutMin.Bounds = ZRect(256, 70, 76, 34);
            numAlertLeadMin.Bounds = ZRect(256, 112, 76, 34);
            calendar.SetZoom(zoom);
            calendar.Bounds = CardRect;
        }

        public void SetZoom(float newZoom)
        {
            newZoom = WidgetSettings.ClampZoom(newZoom);
            if (Math.Abs(zoom - newZoom) < 0.001f) return;
            zoom = newZoom;
            CreateFonts();
            LayoutControls();
            Invalidate();
        }

        TimeUpDown MakeBox(int min, int max, Font font, float x, float y, float w, float h, bool twoDigits, bool wrap)
        {
            TimeUpDown b = new TimeUpDown();
            b.TwoDigits = twoDigits;
            b.Wrap = wrap;
            b.Minimum = min;
            b.Maximum = max;
            b.Increment = 1;
            b.Font = font;
            b.TextAlign = HorizontalAlignment.Center;
            b.BackColor = Theme.Neutral;
            b.ForeColor = Theme.Text;
            b.BorderStyle = BorderStyle.FixedSingle;
            b.Bounds = ZRect(x, y, w, h);
            b.RefreshText();
            Controls.Add(b);
            return b;
        }

        public TimeUpDown[] TimeBoxes
        {
            get { return new TimeUpDown[] { numShutHour, numShutMin, numAlertLeadMin }; }
        }

        // A new one: once, today at the next full hour. In the last hour of the day at 23:59, and only after that tomorrow
        public void LoadForAdd()
        {
            DateTime now = DateTime.Now, next = now.Date.AddHours(now.Hour + 1);
            if (next.Date != now.Date && Scheduler.IsAhead(next.AddMinutes(-1), now)) next = next.AddMinutes(-1);
            editing = null;
            oneTime = true;
            day = next.Date;
            daysMask = ShutdownSchedule.MaskEveryDay;
            customMode = false;
            alertEnabled = true;
            SetBoxes((int)next.TimeOfDay.TotalMinutes, WidgetSettings.StartAlertMinutes);
        }

        public void LoadForEdit(ShutdownSchedule schedule)
        {
            editing = schedule;
            oneTime = schedule.IsOneTime;
            day = schedule.Target > DateTime.Now ? schedule.Date : DateTime.Today;
            daysMask = schedule.DaysMask != 0 ? schedule.DaysMask : ShutdownSchedule.MaskEveryDay;
            customMode = !IsStandardPreset(daysMask);
            alertEnabled = schedule.AlertEnabled;
            int lead = schedule.LeadMinutes;
            SetBoxes(schedule.ShutdownMinutes, lead > 0 && lead <= WidgetSettings.MaxAlertMinutes ? lead : WidgetSettings.StartAlertMinutes);
        }

        void SetBoxes(int shutdown, int lead)
        {
            numShutHour.Value = shutdown / 60;
            numShutMin.Value = shutdown % 60;
            numAlertLeadMin.Value = lead;
            foreach (TimeUpDown box in TimeBoxes) box.RefreshText();
            UpdateAlertBoxState();
            CloseCalendar();
            Invalidate();
        }

        // Called every second: the chosen time may have just passed, or a new day begun
        public void RefreshDay()
        {
            if (oneTime && (TimeWarning != shownWarning || DayText != shownDay)) Invalidate();
        }

        // true = it was open
        public bool CloseCalendar()
        {
            if (!calendar.Visible) return false;
            calendar.Visible = false;
            FocusFirstBox();
            Invalidate();
            return true;
        }

        // The mouse wheel changes the month. false = the calendar is not open
        public bool ScrollCalendar(Point screenPoint, int delta)
        {
            if (!calendar.Visible) return false;
            if (calendar.RectangleToScreen(calendar.ClientRectangle).Contains(screenPoint)) calendar.ShowMonth(delta > 0 ? -1 : 1);
            return true;
        }

        static bool IsStandardPreset(int mask)
        {
            return mask == ShutdownSchedule.MaskEveryDay ||
                   mask == ShutdownSchedule.MaskWeekdays ||
                   mask == ShutdownSchedule.MaskWeekends;
        }

        bool IsPresetActive(int index)
        {
            if (index == 0) return customMode || (daysMask != 0 && !IsStandardPreset(daysMask));
            return !customMode && daysMask == PresetMasks[index];
        }

        public void FocusFirstBox()
        {
            numShutHour.Focus();
            numShutHour.Select(0, numShutHour.Text.Length);
        }

        void UpdateAlertBoxState()
        {
            numAlertLeadMin.Enabled = alertEnabled;
            numAlertLeadMin.ForeColor = alertEnabled ? Theme.Text : Theme.TextMuted;
            numAlertLeadMin.BackColor = alertEnabled ? Theme.Neutral : Theme.Background;
        }

        int CurrentShutdownMinutes { get { return (int)numShutHour.Value * 60 + (int)numShutMin.Value; } }
        int CurrentAlertLead { get { return (int)numAlertLeadMin.Value; } }
        int CurrentAlertMinutes { get { return ((CurrentShutdownMinutes - CurrentAlertLead) % 1440 + 1440) % 1440; } }
        bool IsDaysValid { get { return oneTime || daysMask != 0; } }
        bool IsAlertValid { get { return !alertEnabled || CurrentAlertLead > 0; } }
        bool CanSave { get { return IsDaysValid && IsAlertValid && TimeWarning == null; } }

        // For a one-time shutdown whose time has passed or is less than a minute away (null = it is fine)
        string TimeWarning
        {
            get
            {
                DateTime now = DateTime.Now, run = day.AddMinutes(CurrentShutdownMinutes);
                return !oneTime || Scheduler.IsAhead(run, now) ? null : (run > now ? "Too soon." : "This time has passed.") + " Choose a later time.";
            }
        }

        // "Today (Wed, Dec 23)", "Tomorrow (Thu, Dec 24)" or "Mon, Dec 28"
        string DayText
        {
            get
            {
                string word = Ui.DayWord(day, DateTime.Now), date = Ui.DateLabel(day);
                return word == date ? date : Ui.Capital(word) + " (" + date + ")";
            }
        }

        Rectangle CardRect { get { return ZRect(16, 58, BaseW - 32, 226); } }
        Rectangle DateRect { get { return ZRect(28, 206, BaseW - 56, 34); } }

        Rectangle BackRect { get { return ZRect(10, 9, 32, 30); } }
        Rectangle DeleteRect { get { return ZRect(BaseW - 78, 10, 64, 28); } }
        Rectangle AlertToggleRect { get { return ZRect(28, 118, 40, 22); } }
        Rectangle SaveButtonRect { get { return new Rectangle(Z(16), ClientSize.Height - Z(FooterH) + Z(10), ClientSize.Width - Z(32), Z(42)); } }

        // Only for a new one: [Once | Repeat]
        Rectangle KindRect(int index)
        {
            return ZRect(53 + index * 144, 11, 144, 26);
        }

        Rectangle PresetRect(int index)
        {
            return ZRect(28 + index * 77, 206, 71, 28);
        }

        Rectangle DayRect(int index)
        {
            return ZRect(29 + index * 44, 242, 38, 30);
        }

        void UpdateHover(Point p)
        {
            bool hb = BackRect.Contains(p);
            bool hd = editing != null && DeleteRect.Contains(p);
            bool hs = SaveButtonRect.Contains(p);
            bool hat = AlertToggleRect.Contains(p);
            bool hdate = oneTime && DateRect.Contains(p);
            int hk = -1, hp = -1, hday = -1;
            for (int i = 0; i < 2 && editing == null; i++)
                if (KindRect(i).Contains(p)) { hk = i; break; }
            for (int i = 0; i < PresetLabels.Length && !oneTime; i++)
                if (PresetRect(i).Contains(p)) { hp = i; break; }
            for (int i = 0; i < 7 && !oneTime; i++)
                if (DayRect(i).Contains(p)) { hday = i; break; }

            Cursor = (hb || hd || hs || hat || hdate || hk >= 0 || hp >= 0 || hday >= 0) ? Cursors.Hand : Cursors.Default;
            if (hb != hoverBack || hd != hoverDelete || hs != hoverSave || hat != hoverAlertToggle || hdate != hoverDate ||
                hk != hoverKind || hp != hoverPreset || hday != hoverDay)
            {
                hoverBack = hb;
                hoverDelete = hd;
                hoverSave = hs;
                hoverAlertToggle = hat;
                hoverDate = hdate;
                hoverKind = hk;
                hoverPreset = hp;
                hoverDay = hday;
                Invalidate();
            }
        }

        void ClearHoverState()
        {
            if (hoverBack || hoverDelete || hoverSave || hoverAlertToggle || hoverDate || hoverKind >= 0 || hoverPreset >= 0 || hoverDay >= 0)
            {
                hoverBack = hoverDelete = hoverSave = hoverAlertToggle = hoverDate = false;
                hoverKind = hoverPreset = hoverDay = -1;
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            WidgetForm wf = FindForm() as WidgetForm;
            if (wf != null)
            {
                if (wf.IsResizing)
                {
                    if ((e.Button & MouseButtons.Left) != 0) wf.ContinueResize(Control.MousePosition);
                    else wf.FinishResize();
                    return;
                }
                if (wf.TryHoverResize(this, e.Location))
                {
                    ClearHoverState();
                    return;
                }
            }
            UpdateHover(e.Location);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            WidgetForm wf = FindForm() as WidgetForm;
            if (wf != null && wf.IsResizing) return;
            hoverBack = pressBack = hoverDelete = pressDelete = hoverSave = pressSave = hoverAlertToggle = hoverDate = false;
            hoverKind = hoverPreset = hoverDay = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            WidgetForm wf = FindForm() as WidgetForm;
            if (!Capture && wf != null) wf.FinishResize();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            WidgetForm wf = FindForm() as WidgetForm;
            if (wf != null && wf.TryBeginResize(this, e.Location))
                return;

            if (BackRect.Contains(e.Location))
            {
                pressBack = true;
                Invalidate();
            }
            else if (editing != null && DeleteRect.Contains(e.Location))
            {
                pressDelete = true;
                Invalidate();
            }
            else if (SaveButtonRect.Contains(e.Location))
            {
                pressSave = true;
                Invalidate();
            }
            else if (AlertToggleRect.Contains(e.Location))
            {
                alertEnabled = !alertEnabled;
                UpdateAlertBoxState();
                Invalidate();
            }
            else if (editing == null && (KindRect(0).Contains(e.Location) || KindRect(1).Contains(e.Location)))
            {
                oneTime = KindRect(0).Contains(e.Location);
                CloseCalendar();
                UpdateHover(e.Location);
                Invalidate();
            }
            else if (oneTime)
            {
                if (DateRect.Contains(e.Location)) calendar.Open(day);
            }
            else
            {
                for (int i = 0; i < PresetLabels.Length; i++)
                {
                    if (PresetRect(i).Contains(e.Location))
                    {
                        if (IsPresetActive(i))
                        {
                            // Clicking an already-selected repeat preset deselects it
                            daysMask = 0;
                            customMode = false;
                        }
                        else if (i == 0)
                        {
                            customMode = true;
                        }
                        else
                        {
                            daysMask = PresetMasks[i];
                            customMode = false;
                        }
                        Invalidate();
                        return;
                    }
                }
                for (int i = 0; i < 7; i++)
                {
                    if (DayRect(i).Contains(e.Location))
                    {
                        int bit = 1 << DayBits[i];
                        daysMask ^= bit;
                        customMode = daysMask != 0 && !IsStandardPreset(daysMask);
                        Invalidate();
                        return;
                    }
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            WidgetForm wf = FindForm() as WidgetForm;
            if (wf != null && wf.IsResizing)
            {
                if (e.Button == MouseButtons.Left)
                {
                    wf.FinishResize();
                    UpdateHover(e.Location);
                }
                return;
            }
            if (e.Button != MouseButtons.Left) return;

            if (pressBack)
            {
                pressBack = false;
                Invalidate();
                if (BackRect.Contains(e.Location) && !CloseCalendar())
                {
                    EventHandler h = CancelClicked;
                    if (h != null) h(this, EventArgs.Empty);
                }
            }
            else if (pressDelete)
            {
                pressDelete = false;
                Invalidate();
                if (editing != null && DeleteRect.Contains(e.Location))
                {
                    EventHandler<ScheduleEventArgs> h = DeleteRequested;
                    if (h != null) h(this, new ScheduleEventArgs(editing));
                }
            }
            else if (pressSave)
            {
                pressSave = false;
                Invalidate();
                if (SaveButtonRect.Contains(e.Location))
                    TryCommitAndSave();
            }
        }

        public void TryCommitAndSave()
        {
            numShutHour.Commit();
            numShutMin.Commit();
            numAlertLeadMin.Commit();
            Invalidate();

            if (!CanSave) return;

            ShutdownSchedule result = new ShutdownSchedule();
            result.Id = editing != null ? editing.Id : ShutdownSchedule.NewId();
            result.Enabled = editing != null ? editing.Enabled : true;
            if (oneTime) result.Target = day.AddMinutes(CurrentShutdownMinutes);
            else
            {
                result.ShutdownMinutes = CurrentShutdownMinutes;
                result.DaysMask = daysMask;
            }
            result.AlertEnabled = alertEnabled;
            result.AlertMinutes = CurrentAlertMinutes;
            result.UsesTaskScheduler = editing != null ? editing.UsesTaskScheduler : true;

            EventHandler<ScheduleEventArgs> h = SaveRequested;
            if (h != null) h(this, new ScheduleEventArgs(result));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Background);

            int headerH = Z(HeaderH);
            int footerTop = ClientSize.Height - Z(FooterH);

            // Header
            Rectangle br = BackRect;
            if (hoverBack || pressBack)
                Ui.FillRound(g, pressBack ? Theme.NeutralPressed : Theme.NeutralHover, br, Z(6));
            Ui.DrawBackGlyph(g, Theme.Text, new RectangleF(br.X + Z(8), br.Y + Z(8), Z(14), Z(14)), 1.8f * S);

            if (editing != null)
            {
                Ui.DrawText(g, "Edit schedule", fHeader, ZRect(48, 9, 200, 30), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
                Rectangle dr = DeleteRect;
                if (hoverDelete || pressDelete)
                    Ui.FillRound(g, pressDelete ? Theme.DangerBgPressed : Theme.DangerBg, dr, Z(6));
                Ui.DrawText(g, "Delete", fSection, dr, Theme.Danger,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            }
            else
            {
                Rectangle frame = ZRect(50, 8, 294, 32);
                Ui.FillRound(g, Theme.DialogBackground, frame, Z(7));
                Ui.StrokeRound(g, Theme.Border, frame, Z(7));
                for (int i = 0; i < 2; i++)
                {
                    bool chosen = oneTime == (i == 0);
                    if (chosen || hoverKind == i) Ui.FillRound(g, chosen ? Theme.Accent : Theme.NeutralHover, KindRect(i), Z(5));
                    Ui.DrawText(g, i == 0 ? "Once" : "Repeat", fSection, KindRect(i), chosen ? Theme.OnAccent : hoverKind == i ? Theme.Text : Theme.TextSecondary,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
                }
            }

            using (Pen p = new Pen(Theme.Border))
                g.DrawLine(p, 0, headerH - 1, ClientSize.Width, headerH - 1);

            // Card: Shutdown, Alert (min), and below them the day or the repeat days
            Rectangle cMain = CardRect;
            Ui.FillRound(g, Theme.DialogBackground, cMain, Z(10));
            Ui.StrokeRound(g, CanSave ? Theme.Border : Theme.DangerBorder, cMain, Z(10));

            // Row 1: Shutdown
            Ui.DrawText(g, "Shutdown", fSection, ZRect(28, 70, 126, 34),
                Theme.TextSecondary, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            Ui.DrawText(g, ":", fInputBig,
                new Rectangle(numShutHour.Right, numShutHour.Top, numShutMin.Left - numShutHour.Right, numShutHour.Height),
                Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);

            // Row 2: Alert (min) with minutes box aligned vertically under shutdown minutes
            Ui.DrawToggleSwitch(g, AlertToggleRect, alertEnabled, hoverAlertToggle);
            Ui.DrawText(g, "Alert (min)", fSection, ZRect(76, 112, 170, 34),
                alertEnabled ? Theme.TextSecondary : Theme.TextMuted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left);

            string alertPreview;
            Color previewColor;
            shownWarning = TimeWarning;
            shownDay = DayText;
            if (shownWarning != null)
            {
                alertPreview = shownWarning;
                previewColor = Theme.Danger;
            }
            else if (!alertEnabled)
            {
                alertPreview = "No alert popup before shutdown";
                previewColor = Theme.TextMuted;
            }
            else if (!IsAlertValid)
            {
                alertPreview = "Set at least 1 minute before shutdown";
                previewColor = Theme.Danger;
            }
            else
            {
                alertPreview = string.Format(CultureInfo.InvariantCulture, "Alert at {0} ({1} before)",
                    WidgetSettings.FormatClock(CurrentAlertMinutes), Ui.Minutes(CurrentAlertLead));
                previewColor = Theme.Accent;
            }
            Ui.DrawText(g, alertPreview, fCaption, ZRect(28, 148, BaseW - 56, 24),
                previewColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

            using (Pen dp = new Pen(Theme.Border))
                g.DrawLine(dp, Z(28), Z(174), Z(BaseW - 28), Z(174));
            Ui.DrawText(g, oneTime ? "Date" : "Repeat", fSection, ZRect(28, 182, 120, 20),
                Theme.TextSecondary, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            if (oneTime) PaintOneTime(g);
            else PaintRepeat(g);

            // Footer with full-width primary button
            using (SolidBrush b = new SolidBrush(Theme.Background))
                g.FillRectangle(b, 0, footerTop, ClientSize.Width, ClientSize.Height - footerTop);
            using (Pen p = new Pen(Theme.Border))
                g.DrawLine(p, 0, footerTop, ClientSize.Width, footerTop);

            Rectangle sr = SaveButtonRect;
            bool canSave = CanSave;
            Color saveFill = !canSave
                ? Theme.Neutral
                : (pressSave ? Theme.AccentPressed : hoverSave ? Theme.AccentHover : Theme.Accent);
            Ui.FillRound(g, saveFill, sr, Z(8));
            if (!canSave) Ui.StrokeRound(g, Theme.Border, sr, Z(8));

            string saveLabel = editing == null ? "Add schedule" : "Save schedule";
            Ui.DrawText(g, saveLabel, fButton, sr, canSave ? Theme.OnAccent : Theme.TextMuted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        }

        // The button that opens the calendar: "Today (Wed, Dec 23)"
        void PaintOneTime(Graphics g)
        {
            Rectangle r = DateRect;
            Ui.FillRound(g, hoverDate ? Theme.NeutralHover : Theme.Neutral, r, Z(6));
            Ui.StrokeRound(g, hoverDate ? Theme.Accent : Theme.Border, r, Z(6));
            Ui.DrawCalendarGlyph(g, Theme.Text, new RectangleF(r.Left + Z(12), r.Top + (r.Height - Z(16)) / 2f, Z(16), Z(16)), 1.5f * S);
            Ui.DrawText(g, shownDay, fButton, new Rectangle(r.Left + Z(38), r.Top, r.Width - Z(70), r.Height), Theme.Text,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            Ui.DrawChevron(g, Theme.TextSecondary, new PointF(r.Right - Z(17), r.Top + r.Height / 2f), 0, 1, 4.5f * S, 1.6f * S);
            Ui.DrawText(g, editing != null && !editing.Enabled ? "It is turned off. Turn it on in the list." : "Runs once on this day.", fSub,
                ZRect(28, 246, BaseW - 56, 20), Theme.TextMuted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }

        void PaintRepeat(Graphics g)
        {
            for (int i = 0; i < PresetLabels.Length; i++)
            {
                Rectangle pr = PresetRect(i);
                bool active = IsPresetActive(i);
                Color fill = active
                    ? (hoverPreset == i ? Theme.AccentHover : Theme.Accent)
                    : (hoverPreset == i ? Theme.NeutralHover : Theme.Neutral);
                Ui.FillRound(g, fill, pr, Z(6));
                if (!active) Ui.StrokeRound(g, Theme.Border, pr, Z(6));
                Ui.DrawText(g, PresetLabels[i], fPreset, pr, active ? Theme.OnAccent : Theme.TextSecondary,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            }

            for (int i = 0; i < 7; i++)
            {
                Rectangle dr = DayRect(i);
                bool selected = (daysMask & (1 << DayBits[i])) != 0;
                Color fill = selected
                    ? (hoverDay == i ? Theme.AccentHover : Theme.Accent)
                    : (hoverDay == i ? Theme.NeutralHover : Theme.Neutral);
                Ui.FillRound(g, fill, dr, Z(15));
                if (!selected) Ui.StrokeRound(g, Theme.Border, dr, Z(15));
                Ui.DrawText(g, DayLabels[i], fDay, dr, selected ? Theme.OnAccent : Theme.TextSecondary,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            }

            if (!IsDaysValid)
            {
                Ui.DrawText(g, "Select at least 1 day", fSub, ZRect(148, 182, BaseW - 176, 20),
                    Theme.Danger, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeFonts();
            base.Dispose(disposing);
        }
    }

    // ───────────────────────── Calendar for the day of a one-time shutdown ─────────────────────────
    // Covers the card of the editor while it is open. A click on a day chooses it.
    sealed class CalendarView : Control
    {
        const int MaxDaysAhead = 364; // up to a year, so a date without its year is clear
        const float CellW = 44f, CellH = 27f, GridX = 10f, GridY = 60f;

        static readonly string[] DayLabels = { "Mo", "Tu", "We", "Th", "Fr", "Sa", "Su" };

        Font fTitle, fLabel, fDay;
        float zoom = 1f;
        DateTime month;       // first day of the month that is shown
        int hover;            // what is under the mouse: a day of the month, PrevButton or NextButton (0 = none)
        const int PrevButton = 101, NextButton = 102;

        public DateTime Day { get; private set; }
        public event EventHandler DayChosen;

        float S { get { return zoom * Ui.Scale; } }
        int Z(float v) { return (int)Math.Round(v * S); }
        Rectangle ZRect(float x, float y, float w, float h) { return new Rectangle(Z(x), Z(y), Z(w), Z(h)); }

        public CalendarView()
        {
            Text = "Calendar";
            BackColor = Theme.Background;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            CreateFonts();
        }

        void CreateFonts()
        {
            DisposeFonts();
            fTitle = Ui.TextFont(10f * zoom, FontStyle.Bold);
            fLabel = Ui.TextFont(8.4f * zoom, FontStyle.Bold);
            fDay = Ui.TextFont(9.5f * zoom, FontStyle.Bold);
        }

        void DisposeFonts()
        {
            foreach (Font f in new Font[] { fTitle, fLabel, fDay })
                if (f != null) f.Dispose();
        }

        public void SetZoom(float newZoom)
        {
            zoom = newZoom;
            CreateFonts();
            Invalidate();
        }

        public void Open(DateTime day)
        {
            Day = day;
            month = FirstOfMonth(day);
            hover = 0;
            Visible = true;
            BringToFront();
            Focus(); // so that digits do not go to the boxes below
            Invalidate();
        }

        static DateTime FirstOfMonth(DateTime day)
        {
            return day.AddDays(1 - day.Day);
        }

        static bool CanChoose(DateTime day)
        {
            return day >= DateTime.Today && day <= DateTime.Today.AddDays(MaxDaysAhead);
        }

        // step: -1 = the month before, 1 = the next one. Months without a day that can be chosen are not shown
        public void ShowMonth(int step)
        {
            if (!CanShow(step)) return;
            month = month.AddMonths(step);
            hover = 0;
            Invalidate();
        }

        bool CanShow(int step)
        {
            DateTime next = month.AddMonths(step);
            return step < 0 ? month > DateTime.Today : next <= DateTime.Today.AddDays(MaxDaysAhead);
        }

        Rectangle PrevRect { get { return ZRect(8, 8, 32, 28); } }
        Rectangle NextRect { get { return ZRect(288, 8, 32, 28); } }

        // The weeks start on Monday
        Rectangle DayRect(int dayOfMonth)
        {
            int cell = dayOfMonth - 1 + ((int)month.DayOfWeek + 6) % 7;
            return ZRect(GridX + cell % 7 * CellW, GridY + cell / 7 * CellH, CellW, CellH);
        }

        int HitTest(Point p)
        {
            if (PrevRect.Contains(p)) return CanShow(-1) ? PrevButton : 0;
            if (NextRect.Contains(p)) return CanShow(1) ? NextButton : 0;
            for (int d = 1; d <= DateTime.DaysInMonth(month.Year, month.Month); d++)
                if (DayRect(d).Contains(p)) return CanChoose(month.AddDays(d - 1)) ? d : 0;
            return 0;
        }

        void SetHover(int hit)
        {
            Cursor = hit != 0 ? Cursors.Hand : Cursors.Default;
            if (hit == hover) return;
            hover = hit;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            SetHover(HitTest(e.Location));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            SetHover(0);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            int hit = HitTest(e.Location);
            if (hit == PrevButton || hit == NextButton) ShowMonth(hit == PrevButton ? -1 : 1);
            else if (hit != 0)
            {
                Day = month.AddDays(hit - 1);
                EventHandler h = DayChosen;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            Ui.FillRound(g, Theme.DialogBackground, ClientRectangle, Z(10));
            Ui.StrokeRound(g, Theme.Border, ClientRectangle, Z(10));

            const TextFormatFlags centered = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter;
            foreach (int step in new int[] { -1, 1 })
            {
                Rectangle r = step < 0 ? PrevRect : NextRect;
                if (hover == (step < 0 ? PrevButton : NextButton)) Ui.FillRound(g, Theme.NeutralHover, r, Z(6));
                Ui.DrawChevron(g, CanShow(step) ? Theme.Text : Theme.Border, new PointF(r.Left + r.Width / 2f, r.Top + r.Height / 2f), step, 0, 5f * S, 1.8f * S);
            }
            Ui.DrawText(g, month.ToString("MMMM yyyy", CultureInfo.InvariantCulture), fTitle, ZRect(44, 8, 240, 28), Theme.Text, centered);

            for (int i = 0; i < 7; i++)
                Ui.DrawText(g, DayLabels[i], fLabel, ZRect(GridX + i * CellW, 40, CellW, 18), Theme.TextMuted, centered);
            for (int d = 1; d <= DateTime.DaysInMonth(month.Year, month.Month); d++)
            {
                DateTime day = month.AddDays(d - 1);
                Rectangle r = DayRect(d), mark = Rectangle.Inflate(r, -Z(5), -Z(1));
                bool chosen = day == Day, can = CanChoose(day);
                if (chosen && can) Ui.FillRound(g, hover == d ? Theme.AccentHover : Theme.Accent, mark, Z(7));
                else if (hover == d) Ui.FillRound(g, Theme.NeutralHover, mark, Z(7));
                if (day == DateTime.Today && !chosen) Ui.StrokeRound(g, Theme.Accent, mark, Z(7));
                Ui.DrawText(g, d.ToString(CultureInfo.InvariantCulture), fDay, r,
                    !can ? Color.FromArgb(0x64, 0x70, 0x82) : chosen ? Theme.OnAccent : Theme.Text, centered);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeFonts();
            base.Dispose(disposing);
        }
    }

    // ───────────────────────── Dark theme menu ─────────────────────────
    sealed class DarkMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Theme.Menu; } }
        public override Color ImageMarginGradientBegin { get { return Theme.Menu; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.Menu; } }
        public override Color ImageMarginGradientEnd { get { return Theme.Menu; } }
        public override Color MenuBorder { get { return Theme.Border; } }
        public override Color MenuItemBorder { get { return Theme.MenuHover; } }
        public override Color MenuItemSelected { get { return Theme.MenuHover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Theme.MenuHover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Theme.MenuHover; } }
        public override Color MenuItemPressedGradientBegin { get { return Theme.MenuHover; } }
        public override Color MenuItemPressedGradientEnd { get { return Theme.MenuHover; } }
        public override Color SeparatorDark { get { return Theme.Border; } }
        public override Color SeparatorLight { get { return Theme.Menu; } }
        public override Color CheckBackground { get { return Theme.Menu; } }
        public override Color CheckSelectedBackground { get { return Theme.MenuHover; } }
        public override Color CheckPressedBackground { get { return Theme.MenuHover; } }
        public override Color ButtonSelectedBorder { get { return Theme.MenuHover; } }
    }

    sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkMenuColors())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.Text : Theme.TextMuted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            // Paint the check mark area the same color as the menu background
            using (SolidBrush b = new SolidBrush(Theme.Menu)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Theme.TextSecondary; // submenu arrows (the menu currently has no submenus)
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle r = e.ImageRectangle;
            Graphics g = e.Graphics;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen p = new Pen(Theme.Accent, 1.8f * Ui.Scale))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                g.DrawLines(p, new PointF[]
                {
                    new PointF(r.Left + r.Width * 0.20f, r.Top + r.Height * 0.52f),
                    new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.74f),
                    new PointF(r.Left + r.Width * 0.82f, r.Top + r.Height * 0.28f)
                });
            }
            g.SmoothingMode = old;
        }
    }

    // ───────────────────────── Win32 API ─────────────────────────
    static class Native
    {
        public static readonly bool IsWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;

        public const int WM_CLOSE = 0x0010;
        public const int WM_QUERYENDSESSION = 0x0011;
        public const int WM_WINDOWPOSCHANGING = 0x0046;
        public const int WM_MOVING = 0x0216;
        const int WM_NCLBUTTONDOWN = 0x00A1;
        const int HTCAPTION = 2;
        const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
        public static readonly IntPtr HWND_TOP = IntPtr.Zero;
        public static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const MessageBoxOptions MessageOnTop = (MessageBoxOptions)0x00040000; // MB_TOPMOST
        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        public const int FgUnknown = -1, FgOther = 0, FgDesktop = 1, FgOwn = 2;
        static readonly int CurrentPid = Process.GetCurrentProcess().Id;

        // Taskbar, Start menu, tray, etc.: shell windows that do not change the show-desktop state
        static readonly string[] ShellClasses =
        {
            "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
            "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow"
        };

        [StructLayout(LayoutKind.Sequential)]
        struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x, y, cx, cy;
            public uint flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint command);

        // Brings the message that this window is showing to the front of all windows
        public static void RaiseMessage(IntPtr owner)
        {
            IntPtr message = GetWindow(owner, 6); // GW_ENABLEDPOPUP: the window itself if there is no message
            if (message != owner) SetZOrder(message, HWND_TOPMOST);
        }
        const int ASFW_ANY = -1;
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("kernel32.dll")] static extern uint GetOEMCP();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool MoveFileEx(string from, string to, int flags);
        const int MOVEFILE_REPLACE_EXISTING = 1, MOVEFILE_WRITE_THROUGH = 8;

        // Moves a file over an existing one in a single step
        public static bool MoveOver(string from, string to, out int error)
        {
            bool ok = MoveFileEx(from, to, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH);
            error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }

        public static void EnableDpiAwareness()
        {
            if (!IsWindows) return;
            try { SetProcessDPIAware(); } catch (Exception) { }
        }

        public static void BeginDrag(IntPtr hwnd)
        {
            if (!IsWindows) return;
            try
            {
                ReleaseCapture();
                SendMessage(hwnd, WM_NCLBUTTONDOWN, new IntPtr(HTCAPTION), IntPtr.Zero);
            }
            catch (Exception) { }
        }

        // Allow another process (the widget that is already running) to bring its window to the front
        public static void AllowAnyForeground()
        {
            if (!IsWindows) return;
            try { AllowSetForegroundWindow(ASFW_ANY); } catch (Exception) { }
        }

        public static IntPtr Foreground()
        {
            if (!IsWindows) return IntPtr.Zero;
            try { return GetForegroundWindow(); } catch (Exception) { return IntPtr.Zero; }
        }

        public static void SetZOrder(IntPtr hwnd, IntPtr insertAfter)
        {
            if (!IsWindows) return;
            try { SetWindowPos(hwnd, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); }
            catch (Exception) { }
        }

        public static void ForceBottom(IntPtr lParam)
        {
            if (lParam == IntPtr.Zero) return;
            try
            {
                WINDOWPOS wp = (WINDOWPOS)Marshal.PtrToStructure(lParam, typeof(WINDOWPOS));
                wp.hwndInsertAfter = HWND_BOTTOM;
                wp.flags &= ~SWP_NOZORDER;
                Marshal.StructureToPtr(wp, lParam, false);
            }
            catch (Exception) { }
        }

        // Read/write the lParam of WM_MOVING (RECT*)
        public static bool TryReadRect(IntPtr lParam, out Rectangle rect)
        {
            rect = Rectangle.Empty;
            if (!IsWindows || lParam == IntPtr.Zero) return false;
            try
            {
                RECT r = (RECT)Marshal.PtrToStructure(lParam, typeof(RECT));
                rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void WriteRect(IntPtr lParam, Rectangle rect)
        {
            try
            {
                RECT r;
                r.Left = rect.Left;
                r.Top = rect.Top;
                r.Right = rect.Right;
                r.Bottom = rect.Bottom;
                Marshal.StructureToPtr(r, lParam, false);
            }
            catch (Exception) { }
        }

        public static int ForegroundKind()
        {
            if (!IsWindows) return FgUnknown;
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return FgUnknown;

                uint pid;
                GetWindowThreadProcessId(fg, out pid);
                if (pid == (uint)CurrentPid) return FgOwn;

                StringBuilder sb = new StringBuilder(128);
                GetClassName(fg, sb, sb.Capacity);
                string cls = sb.ToString();
                if (cls == "WorkerW" || cls == "Progman") return FgDesktop;
                if (Array.IndexOf(ShellClasses, cls) >= 0) return FgUnknown;
                return FgOther;
            }
            catch (Exception)
            {
                return FgUnknown;
            }
        }

        // Windows 11 rounded corners (DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2)
        public static bool TryRoundCorners(IntPtr hwnd)
        {
            if (!IsWindows) return false;
            try
            {
                int round = 2;
                return DwmSetWindowAttribute(hwnd, 33, ref round, 4) == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // DWMWA_BORDER_COLOR = 34 (COLORREF: 0x00BBGGRR)
        public static void TrySetBorderColor(IntPtr hwnd, Color color)
        {
            if (!IsWindows) return;
            try
            {
                int colorRef = color.R | (color.G << 8) | (color.B << 16);
                DwmSetWindowAttribute(hwnd, 34, ref colorRef, 4);
            }
            catch (Exception) { }
        }

        // Dark title bar (DWMWA_USE_IMMERSIVE_DARK_MODE = 20, 19 on older builds)
        public static void TryDarkTitleBar(IntPtr hwnd)
        {
            if (!IsWindows) return;
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(hwnd, 20, ref on, 4) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, 4);
            }
            catch (Exception) { }
        }

        // Console code page for reading schtasks/shutdown output (error messages) correctly
        public static Encoding OemEncoding()
        {
            if (!IsWindows) return null;
            try { return Encoding.GetEncoding((int)GetOEMCP()); }
            catch (Exception) { return null; }
        }
    }
}
