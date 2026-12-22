using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Portly.Config;
using Portly.Core;
using Portly.Packages;
using Portly.Services;
using Portly.Tools;

namespace Portly.CoreTests
{
    static partial class Program
    {
        /// <summary>"My own files" with the real server class and SqlImport, on every installed MySQL / MariaDB.</summary>
        static void Suite_ProjectImportServer()
        {
            Paths.EnsureAll();
            var s = Settings.Current;
            int oldPort = s.MysqlPort;
            var oldEngine = s.DbEngine;
            var oldPassword = s.MysqlRootPassword;
            var oldRoot = s.DocumentRoot;
            var keepServer = ProjectImport.Db;
            var svc = ServiceManager.MySql;
            var temp = ToolsTemp();
            I18n.Load("en");
            ProjectImport.Db = new ProjectImport.Server();
            try
            {
                foreach (var e in new[] { new { Engine = "mariadb", Port = 13421 }, new { Engine = "mysql", Port = 13422 } })
                {
                    s.DbEngine = e.Engine;
                    if (PackageTypes.ActiveDir(e.Engine) == null) { Console.WriteLine("  SKIP " + e.Engine + ": not installed"); continue; }
                    ProvideTemplates();
                    s.MysqlPort = e.Port;
                    s.MysqlRootPassword = "";
                    var tag = e.Engine + " own files: ";
                    try
                    {
                        svc.StartAsync().GetAwaiter().GetResult();
                        Check(tag + "server running", svc.State == ServiceState.Running, svc.LastError);
                        if (svc.State != ServiceState.Running) continue;
                        Database.DropStaleImportUsers();
                        Run(tag + "folder and dump", () => OwnFolderAndDump(tag, temp, "ownf"));
                        Run(tag + "zip", () => OwnZip(tag, temp));
                        Run(tag + "hostile dump", () => OwnHostile(tag, temp));
                        Run(tag + "cancel", () => OwnCancel(tag, temp));
                        Run(tag + "view and trigger", () => OwnViewTrigger(tag, temp));
                        Run(tag + "moved databases", () => OwnMovedDatabases(tag));
                        Run(tag + "root password", () =>
                        {
                            var err = Database.ChangeRootPassword("R00t \"pw' ş\\x");
                            Check(tag + "root password set", err == null, err);
                            if (err != null) return;
                            try { OwnFolderAndDump(tag + "with a root password: ", temp, "ownpw"); }
                            finally { Database.ChangeRootPassword(""); }
                        });
                    }
                    finally
                    {
                        try { svc.StopAsync().GetAwaiter().GetResult(); } catch { }
                        s.MysqlPort = oldPort;
                        s.DbEngine = oldEngine;
                        s.MysqlRootPassword = oldPassword;
                    }
                }
            }
            finally
            {
                ProjectImport.Db = keepServer;
                s.DocumentRoot = oldRoot;
                s.Save();   // changing the root password saved the test's port and projects folder
                RemoveTree(temp);
            }
        }

        static ProjectImport.Options OwnOptions(string source, string name, string sql)
        {
            var info = Look(source);
            return new ProjectImport.Options
            {
                Source = info, Name = name, CreateDb = true, DbName = name, PatchConfig = true,
                SqlFile = sql ?? info.SqlCandidates.FirstOrDefault(),
            };
        }

        static string OwnDrop(string db) { Exec("DROP DATABASE IF EXISTS `" + db + "`;"); return db; }

        static void OwnFolderAndDump(string tag, string temp, string name)
        {
            var www = NewProjects(temp);
            OwnDrop(name);
            var src = NewDir(temp, "index.php");
            Put(src, "wp-config.php", LiveWp);
            var sql = Path.Combine(temp, name + ".sql");
            Touch(sql, "CREATE DATABASE `live`;\nUSE `live`;\nCREATE TABLE t (a varchar(40));\nINSERT INTO t VALUES ('" + Turkish + "');\n");
            var res = Go(OwnOptions(src, name, sql));
            Check(tag + "folder and dump end to end", res.Sql != null && res.Sql.Ok && res.Sql.Errors == 0 &&
                Query("SET NAMES utf8mb4; SELECT a FROM " + name + ".t;") == Turkish && Get(Path.Combine(www, name), "wp-config.php").Contains("'" + name + "'"), res.Text);
            Check(tag + "no import account left", ImportAccounts() == "", ImportAccounts());
            OwnDrop(name);
        }

        static void OwnZip(string tag, string temp)
        {
            var www = NewProjects(temp);
            OwnDrop("ownz");
            var src = NewDir(temp, "public_html/index.php");
            using (var file = File.Create(Path.Combine(src, "database.sql.gz")))
            using (var gz = new GZipStream(file, CompressionMode.Compress))
            {
                var bytes = Encoding.UTF8.GetBytes("CREATE TABLE z (a int);\nINSERT INTO z VALUES (7);\n");
                gz.Write(bytes, 0, bytes.Length);
            }
            var zip = Path.Combine(temp, "ownz-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".zip");
            ZipFile.CreateFromDirectory(src, zip);
            var options = OwnOptions(zip, "ownz", null);
            var res = Go(options);
            Check(tag + "zip with public_html and a .sql.gz", options.SqlFile != null && Has(Path.Combine(www, "ownz"), "public_html/index.php") &&
                Sites.ScanAll().Single(x => x.Name == "ownz").DocRoot.EndsWith("public_html") &&
                Query("SELECT a FROM ownz.z;") == "7" && ImportAccounts() == "", options.SqlFile + " " + res.Text);
            OwnDrop("ownz");
        }

        static void OwnHostile(string tag, string temp)
        {
            var www = NewProjects(temp);
            OwnDrop("ownh");
            OwnDrop("own_victim");
            Exec("CREATE DATABASE own_victim; CREATE TABLE own_victim.keep (a int); INSERT INTO own_victim.keep VALUES (42);");
            var accounts = Query("SELECT CONCAT(User,'@',Host) FROM mysql.user ORDER BY 1;");
            var src = NewDir(temp, "index.php");
            var sql = Path.Combine(temp, "ownh.sql");
            Touch(sql, "CREATE TABLE ok (a int);\nDROP DATABASE own_victim;\nDELETE FROM own_victim.keep;\nDROP TABLE mysql.user;\n" +
                "CREATE USER 'evil'@'localhost';\nGRANT ALL ON *.* TO 'evil'@'localhost';\nSET PASSWORD FOR 'root'@'localhost' = 'x';\n");
            var res = Go(OwnOptions(src, "ownh", sql));
            Check(tag + "hostile dump: refused statements, other database and accounts intact", res.Sql.Errors >= 5 &&
                Query("SELECT a FROM own_victim.keep;") == "42" && Query("SELECT CONCAT(User,'@',Host) FROM mysql.user ORDER BY 1;") == accounts &&
                Query("SHOW TABLES FROM ownh;") == "ok", res.Sql.Errors + " " + res.Sql.Message);

            Touch(sql, "USE `one`;\nCREATE TABLE a (x int);\nUSE `own_victim`;\nDROP TABLE keep;\n");
            var error = Catch(() => Go(OwnOptions(src, "ownh2", sql)));
            Check(tag + "a second database: nothing is left", error != null && error.Contains("own_victim") && !Database.Exists("ownh2") &&
                Listing(www) == "ownh" && ImportAccounts() == "" && Query("SELECT a FROM own_victim.keep;") == "42", error);
            OwnDrop("ownh");
            OwnDrop("own_victim");
        }

        static void OwnCancel(string tag, string temp)
        {
            var www = NewProjects(temp);
            OwnDrop("ownc");
            var src = NewDir(temp, "index.php");
            var sql = Path.Combine(temp, "ownc.sql");
            Touch(sql, "CREATE TABLE s (a int);\nINSERT INTO s SELECT SLEEP(120);\n" + string.Concat(Enumerable.Repeat("INSERT INTO s VALUES (1);\n", 200000)));
            var cts = new CancellationTokenSource();
            bool sleeping = false;
            var canceller = new Thread(() =>
            {
                var until = Stopwatch.StartNew();
                while (!sleeping && until.ElapsedMilliseconds < 30000)
                {
                    Thread.Sleep(300);
                    sleeping = Query("SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE USER LIKE 'portly\\_imp\\_%' AND INFO LIKE '%SLEEP%';") == "1";
                }
                cts.Cancel();
            });
            var options = OwnOptions(src, "ownc", sql);
            var watch = Stopwatch.StartNew();
            canceller.Start();
            var error = Catch(() => Go(options, cts.Token));
            canceller.Join();
            Check(tag + "cancel during the import: no database, account or folder", sleeping && error != null && error.Contains("Canceled") &&
                !Database.Exists("ownc") && ImportAccounts() == "" && Listing(www) == "" && watch.ElapsedMilliseconds < 45000,
                sleeping + " " + watch.ElapsedMilliseconds + " ms " + error + " [" + ImportAccounts() + "]");
        }

        static void OwnViewTrigger(string tag, string temp)
        {
            var www = NewProjects(temp);
            OwnDrop("ownv");
            var src = NewDir(temp, "index.php");
            var sql = Path.Combine(temp, "ownv.sql");
            Touch(sql, "CREATE TABLE t (a int);\nCREATE TABLE log (a int);\n" +
                "CREATE DEFINER=`liveuser`@`localhost` SQL SECURITY DEFINER VIEW v AS SELECT a FROM t;\n" +
                "DELIMITER ;;\n/*!50003 CREATE*/ /*!50017 DEFINER=`liveuser`@`localhost`*/ /*!50003 TRIGGER tr AFTER INSERT ON t FOR EACH ROW INSERT INTO log VALUES (NEW.a) */;;\nDELIMITER ;\n");
            var res = Go(OwnOptions(src, "ownv", sql));
            var trigger = Catch(() => Exec("INSERT INTO ownv.t VALUES (5);"));
            Check(tag + "view and trigger of the dump work afterwards", res.Sql.Errors == 0 && trigger == null &&
                Query("SELECT a FROM ownv.v;") == "5" && Query("SELECT a FROM ownv.log;") == "5", trigger ?? res.Sql.Message);
            var left = ImportAccounts().Split('\n').Where(x => x != "").ToList();
            Func<string, bool> locked = a => Query("SHOW CREATE USER '" + a.Replace("@", "'@'") + "';").Contains("ACCOUNT LOCK");
            Check(tag + "the account left over is locked", left.Count > 0 && left.Select(a => a.Split('@')[0]).Distinct().Count() == 1 && left.All(locked), string.Join(" ", left));
            ProjectImport.CleanStale();
            Check(tag + "CleanStale keeps it while the database is there", ImportAccounts().Split('\n').Count(x => x != "") == left.Count && Query("SELECT a FROM ownv.v;") == "5", ImportAccounts());
            OwnDrop("ownv");
            ProjectImport.CleanStale();
            Check(tag + "and drops it once the database is gone", ImportAccounts() == "", ImportAccounts());

            // something fails after a good import: the database goes first, so the locked account can be dropped
            var error = Catch(() => Go(OwnOptions(src, "ownv2", sql), progress: (p, d, t) => { if (p == I18n.T("project.own.finishing")) throw new IOException("late"); }));
            Check(tag + "failure after the import leaves neither database nor account", error != null && error.Contains("late") &&
                !Database.Exists("ownv2") && ImportAccounts() == "", error + " [" + ImportAccounts() + "]");
        }

        /// <summary>The loader of "Move from Laragon / XAMPP": the dump picks its database, errors are counted.</summary>
        static void OwnMovedDatabases(string tag)
        {
            OwnDrop("own_moved");
            var head = Encoding.ASCII.GetBytes("/*!40101 SET NAMES utf8mb4 */;\nCREATE DATABASE /*!32312 IF NOT EXISTS*/ `own_moved`;\nUSE `own_moved`;\n" +
                "CREATE TABLE b (a blob, c varchar(40));\nINSERT INTO b VALUES (_binary '");
            var blob = new byte[] { 0x80, 0xFF, 0xFE, 0x0D, 0x41 };
            var tail = Encoding.UTF8.GetBytes("','" + Turkish + "');\nTHIS IS NOT SQL;\nCREATE TABLE after_error (a int);\n");
            var file = BytesFile("moved.sql", head.Concat(blob).Concat(tail).ToArray());
            var errors = Importer.Load(file);
            Check(tag + "moved dump: one error counted, the rest loaded, bytes kept", errors == 1 &&
                Query("SHOW TABLES FROM own_moved LIKE 'after_error';") == "after_error" && Query("SELECT HEX(a) FROM own_moved.b;") == "80FFFE0D41" &&
                Query("SET NAMES utf8mb4; SELECT c FROM own_moved.b;") == Turkish, errors + " " + Query("SELECT HEX(a) FROM own_moved.b;"));
            OwnDrop("own_moved");
        }
    }
}
