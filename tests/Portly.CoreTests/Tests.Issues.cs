using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Portly.Core;
using Portly.Packages;

namespace Portly.CoreTests
{
    static partial class Program
    {
        /// <summary>Fixes for reported issues: #5 (Windows shutdown) and #6 (MariaDB alone, "Later" notices).</summary>
        static void Suite_Issues()
        {
            var s = Settings.Current;

            // ---- #6: "Later" hides a notice for days, not only until the next start ----
            var key = "php/99.0.0";
            Check("later: not hidden before", !s.IsLater(key));
            s.Later(key);
            Check("later: hidden after Later", s.IsLater(key) && !s.IsLater("php/99.0.1"));
            s.Raw.Set("updates", "Later", "php/99.0.0@2000-01-01|mysql/99.0.0@2999-01-01");
            Check("later: an expired day no longer hides it", !s.IsLater(key) && s.IsLater("mysql/99.0.0"));
            s.Later("redis/99.0.0");
            Check("later: expired entries are dropped when saving", !s.Raw.Get("updates", "Later", "").Contains("2000-01-01"), s.Raw.Get("updates", "Later", ""));
            s.Raw.Set("updates", "Later", "");

            // ---- #6: only MariaDB installed -> the database card uses MariaDB ----
            var engine = s.Raw.Get("services", "DbEngine", "");
            string fake = null;
            if (PackageTypes.Installed("mysql").Count == 0 && PackageTypes.Installed("mariadb").Count == 0)
            {
                try
                {
                    s.DbEngine = "mysql";
                    Check("engine: nothing installed keeps the choice", s.DbEngine == "mysql");
                    fake = Path.Combine(Paths.BinOf("mariadb"), "mariadb-99.0.0");
                    var detect = Path.Combine(fake, PackageTypes.Get("mariadb").DetectFile);
                    Directory.CreateDirectory(Path.GetDirectoryName(detect));
                    File.WriteAllText(detect, "");
                    Check("engine: MySQL chosen but only MariaDB installed -> MariaDB", s.DbEngine == "mariadb" && ServiceMarker());
                }
                finally
                {
                    if (fake != null) try { Directory.Delete(fake, true); } catch { }
                    s.Raw.Set("services", "DbEngine", engine);
                }
                Check("engine: back to the stored choice when MariaDB is gone", s.DbEngine == (engine == "mariadb" ? "mariadb" : "mysql"));
            }

            // ---- 2.0.4: the database engine becomes a saved choice when the first engine is installed ----
            if (PackageTypes.Installed("mysql").Count == 0 && PackageTypes.Installed("mariadb").Count == 0)
            {
                var savedKey = s.Raw.Get("services", "DbEngine", "");
                var made = new List<string>();
                Action<string, string> fakeInstall = (type, folder) =>
                {
                    var dir = Path.Combine(Paths.BinOf(type), folder);
                    var detect = Path.Combine(dir, PackageTypes.Get(type).DetectFile);
                    Directory.CreateDirectory(Path.GetDirectoryName(detect));
                    File.WriteAllText(detect, "");
                    made.Add(dir);
                };
                try
                {
                    // a new install: MariaDB alone
                    s.Raw.Set("services", "DbEngine", "");
                    fakeInstall("mariadb", "mariadb-99.1.0");
                    s.RememberDbEngine("mariadb");
                    Check("engine: MariaDB installed first is saved as the engine", s.Raw.Get("services", "DbEngine", "") == "mariadb" && s.DbEngine == "mariadb");
                    fakeInstall("mysql", "mysql-99.4.0");
                    s.RememberDbEngine("mysql");
                    Check("engine: installing MySQL afterwards switches nothing", s.Raw.Get("services", "DbEngine", "") == "mariadb" && s.DbEngine == "mariadb");
                    foreach (var d in made) try { Directory.Delete(d, true); } catch { }
                    made.Clear();

                    // an existing install: MySQL, no saved choice (older Portly), MariaDB added
                    s.Raw.Set("services", "DbEngine", "");
                    fakeInstall("mysql", "mysql-99.4.0");
                    Check("engine: existing MySQL without a saved choice is MySQL", s.DbEngine == "mysql");
                    fakeInstall("mariadb", "mariadb-99.1.0");
                    s.RememberDbEngine("mariadb");
                    Check("engine: adding MariaDB to an existing MySQL keeps MySQL", s.Raw.Get("services", "DbEngine", "") == "mysql" && s.DbEngine == "mysql");
                    foreach (var d in made) try { Directory.Delete(d, true); } catch { }
                    made.Clear();

                    // a saved choice naming an engine that is not installed (Settings saved before any package)
                    s.Raw.Set("services", "DbEngine", "mysql");
                    fakeInstall("mariadb", "mariadb-99.1.0");
                    s.RememberDbEngine("mariadb");
                    Check("engine: a saved MySQL that is not installed gives way to the installed MariaDB", s.Raw.Get("services", "DbEngine", "") == "mariadb");
                }
                finally
                {
                    foreach (var d in made) try { Directory.Delete(d, true); } catch { }
                    s.Raw.Set("services", "DbEngine", savedKey);
                }
            }

            // ---- #7: packages made smaller on purpose ----
            Check("package check: on by default", s.CheckPackageFiles);
            var pkg = Path.Combine(Paths.Tmp, "integrity-test", "demo-1.0.0");
            try
            {
                Directory.CreateDirectory(Path.Combine(pkg, "bin"));
                Directory.CreateDirectory(Path.Combine(pkg, "docs"));
                foreach (var f in new[] { "bin/demo.exe", "bin/keep.dll", "bin/extra.dll", "docs/manual.txt" })
                    File.WriteAllText(Path.Combine(pkg, f), "content of " + f);
                Integrity.Record(pkg);
                File.Delete(Path.Combine(pkg, "bin", "extra.dll"));
                Directory.Delete(Path.Combine(pkg, "docs"), true);
                var found = Integrity.Check(pkg, false);
                Check("keep as is: files removed on purpose are reported first", found != null && found.Count == 2, found == null ? "no list" : string.Join(", ", found.Missing));
                Integrity.Accept(found);
                var after = Integrity.Check(pkg, false);
                Check("keep as is: nothing is reported after accepting", after != null && after.Count == 0);
                File.Delete(Path.Combine(pkg, "bin", "keep.dll"));
                var later = Integrity.Check(pkg, true);
                Check("keep as is: a file removed later is still found", later != null && later.Missing.Count == 1 && later.Missing[0].EndsWith("keep.dll"), later == null ? "no list" : string.Join(", ", later.Missing));
            }
            finally { try { Directory.Delete(Path.GetDirectoryName(pkg), true); } catch { } }

            if (!OS.IsWindows) return;

            // ---- #5: stopping without starting another program (a new program fails while Windows shuts down) ----
            var name = "portly-test-" + Guid.NewGuid().ToString("N");
            using (var ev = new EventWaitHandle(false, EventResetMode.ManualReset, name))
            {
                Check("named event: set by name", ProcessUtil.SetNamedEvent(name) && ev.WaitOne(0));
            }
            Check("named event: a missing one is reported", !ProcessUtil.SetNamedEvent(name + "-missing"));
            Check("postgres signal: no server, no pipe", !ProcessUtil.SendPgSignal(999999, 2));

            // a parent with a child: both end, and no taskkill.exe is started for it
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var p = Process.Start(new ProcessStartInfo(cmd, "/c ping -n 60 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false });
            int child = 0;
            for (int i = 0; i < 50 && child == 0; i++)
            {
                child = ProcessUtil.Processes().Where(e => e.ParentPid == p.Id && e.Exe.Equals("PING.EXE", StringComparison.OrdinalIgnoreCase)).Select(e => e.Pid).FirstOrDefault();
                if (child == 0) Thread.Sleep(100);
            }
            Check("process list: the child is found with its parent", child != 0);
            var before = ProcessUtil.Processes().Select(e => e.Pid).ToList();
            ProcessUtil.KillTree(p.Id);
            bool parentGone = p.WaitForExit(5000);
            bool childGone = child != 0 && WaitGone(child, 5000);
            Check("kill tree: parent and child ended", parentGone && childGone);
            Check("kill tree: no helper program started", !ProcessUtil.Processes().Any(e => !before.Contains(e.Pid) && e.Exe.Equals("taskkill.exe", StringComparison.OrdinalIgnoreCase)));
        }

        static bool ServiceMarker() { return PackageTypes.Installed("mariadb").Count == 1; }

        static bool WaitGone(int pid, int ms)
        {
            var until = DateTime.Now.AddMilliseconds(ms);
            while (DateTime.Now < until)
            {
                try { using (var x = Process.GetProcessById(pid)) if (x.HasExited) return true; }
                catch (ArgumentException) { return true; }
                Thread.Sleep(50);
            }
            return false;
        }
    }
}
