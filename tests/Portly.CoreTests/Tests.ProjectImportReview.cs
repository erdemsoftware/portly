using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Portly.Config;
using Portly.Core;
using Portly.Tools;

namespace Portly.CoreTests
{
    static partial class Program
    {
        /// <summary>Cases found in review: a settings file that cannot be put back, odd layouts, the web root, disk space.</summary>
        static void Suite_ProjectImportReview()
        {
            var keepServer = ProjectImport.Db;
            var keepWp = ProjectImport.Wp;
            var keepFree = ProjectImport.FreeSpace;
            var keepRoot = Settings.Current.DocumentRoot;
            var temp = ToolsTemp();
            I18n.Load("en");
            try
            {
                Run("review settings restore", () => ReviewRestore(temp));
                Run("review safe write", () => ReviewSafeWrite(temp));
                Run("review layouts", () => ReviewLayouts(temp));
                Run("review web root", () => ReviewWebRoot(temp));
                Run("review disk space", () => ReviewSpace(temp));
            }
            finally
            {
                ProjectImport.Db = keepServer;
                ProjectImport.Wp = keepWp;
                ProjectImport.FreeSpace = keepFree;
                Settings.Current.DocumentRoot = keepRoot;
                RemoveTree(temp);
            }
        }

        static void ReviewRestore(string temp)
        {
            var sql = Path.Combine(temp, "r.sql");
            Touch(sql, "SELECT 1;");

            // cancel in the WP-CLI step while the rewritten wp-config.php cannot be written back
            foreach (var kind in OS.IsWindows ? new[] { "replaced by a folder", "held open", "held shortly" } : new[] { "replaced by a folder" })
            {
                var www = NewProjects(temp);
                NewServer();
                var name = "rs" + Guid.NewGuid().ToString("N").Substring(0, 6);
                var dir = Path.Combine(www, name);
                Put(dir, "index.php", "x");
                Put(dir, "wp-config.php", LiveWp);
                var config = Path.Combine(dir, "wp-config.php");
                var backups = Path.Combine(Paths.Backup, "projects", name);
                var cts = new CancellationTokenSource();
                FileStream held = null;
                ProjectImport.Wp = (d, a, log, ct) =>
                {
                    if (kind == "replaced by a folder") { File.Delete(config); Directory.CreateDirectory(config); }
                    else
                    {
                        held = new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (kind == "held shortly") new Thread(() => { Thread.Sleep(900); held.Dispose(); }).Start();
                    }
                    cts.Cancel();
                    throw new OperationCanceledException(ct);
                };
                var o = new ProjectImport.Options { Source = Look(dir), CreateDb = true, DbName = name, SqlFile = sql, PatchConfig = true, WpReplaceUrl = true };
                var error = Catch(() => Go(o, cts.Token));
                if (held != null) held.Dispose();
                var saved = Directory.Exists(backups) ? Directory.GetFiles(backups, "*", SearchOption.AllDirectories) : new string[0];

                if (kind == "held shortly")
                    Check("restore: a short lock is waited out", error != null && error.StartsWith("OperationCanceled") && File.ReadAllText(config) == LiveWp && saved.Length == 0, error);
                else
                {
                    Check("restore: cancel says the settings file could not be put back (" + kind + ")", error != null && saved.Length == 1
                        && error.StartsWith("Exception") && error.Contains(I18n.T("project.own.restoreFailed", config, saved[0])), error);
                    Check("restore: the original is kept (" + kind + ")", saved.Length == 1 && File.ReadAllText(saved[0]) == LiveWp, string.Join(",", saved));
                }
                Check("restore: no temporary file is left (" + kind + ")", !Directory.GetFiles(dir, ".portly-new-*").Any(), Listing(dir));
            }
        }

        static void ReviewSafeWrite(string temp)
        {
            if (!OS.IsWindows)
                foreach (var mode in new[] { UnixFileMode.UserRead, UnixFileMode.UserRead | UnixFileMode.GroupRead,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, UnixFileMode.UserRead | UnixFileMode.UserWrite })
                {
                    var f = Path.Combine(NewDir(temp), "wp-config.php");
                    File.WriteAllText(f, "old");
                    File.SetUnixFileMode(f, mode);
                    var error = Catch(() => ProjectConfig.SafeWrite(f, Encoding.ASCII.GetBytes("new")));
                    Check("safe write: the rights stay " + mode, error == null && File.ReadAllText(f) == "new" && File.GetUnixFileMode(f) == mode, error ?? File.GetUnixFileMode(f).ToString());
                }
            var dir = NewDir(temp);
            Put(dir, "wp-config.php", LiveWp);
            var file = Path.Combine(dir, "wp-config.php");
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
            string backup;
            var err = ProjectConfig.Detect(dir).Patch(dir, "new", "root", "", 3306, null, Path.Combine(temp, "bk1"), out backup);
            Check("safe write: patched, read-only kept, nothing left next to it", err == null && File.ReadAllText(file).Contains("'new'")
                && (File.GetAttributes(file) & FileAttributes.ReadOnly) != 0 && Listing(dir) == "wp-config.php", err + " " + Listing(dir));
            File.SetAttributes(file, FileAttributes.Normal);

            if (!OS.IsWindows) return;
            File.WriteAllText(file, LiveWp);
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                err = ProjectConfig.Detect(dir).Patch(dir, "new", "root", "", 3306, null, Path.Combine(temp, "bk2"), out backup);
            Check("safe write: a held file stays as it was, not emptied", err != null && backup == null && File.ReadAllText(file) == LiveWp && Listing(dir) == "wp-config.php", err);
        }

        static void ReviewLayouts(string temp)
        {
            NewProjects(temp);
            Action<string, string, string[]> layout = (name, root, files) =>
            {
                var zip = Look(Zip(temp, "l.zip", files));
                var folder = Look(NewDir(temp, files));
                Check("layout: " + name, zip.Problem == null && folder.Problem == null && zip.ContentRoot == root && folder.ContentRoot == root,
                    "zip '" + zip.ContentRoot + "' folder '" + folder.ContentRoot + "' " + zip.Problem + folder.Problem);
            };
            layout("an index at the top and folders named like hosting ones", "", new[] { "index.php", "config.php", "admin/index.php", "statistics/stats.php", "templates/default/html/index.html" });
            foreach (var word in new[] { "imap", "web_users", "error_docs", "anon_ftp", "mail", "domains" })
                layout("a program with a folder '" + word + "'", "", new[] { "index.php", word + "/a.php", "tpl/html/index.html" });
            layout("public/ is a project too, whatever lies next to it", "", new[] { "public/index.php", "statistics/a.php", "app/b.php" });
            layout(".cpanel wins over an index", "public_html", new[] { "index.php", "public_html/index.php", ".cpanel/x" });
            layout(".ssh with a website folder wins over an index", "public_html", new[] { "index.php", "public_html/index.php", ".ssh/id_rsa" });
            layout(".ssh without a website folder does not", "", new[] { "index.php", ".ssh/id_rsa" });
            layout("own pages above a folder of documents: everything", "", new[] { "home.php", ".htaccess", "inc/db.php", "docs/html/index.html" });
            layout("code two levels above the website folder", "", new[] { "lib/boot.php", "site/httpdocs/index.php" });
            layout("code one level up, not at the top", "shop", new[] { "shop/app/boot.php", "shop/httpdocs/index.php" });
            layout("wrappers without code, down to the website folder", "backup/2026/public_html", new[] { "backup/2026/public_html/index.php", "backup/2026/mail/x", "backup/2026/notes.txt" });
            layout("wrappers that already look like a project are not searched further", "backup/2026", new[] { "backup/2026/public_html/index.php", "backup/2026/notes.txt" });
        }

        static void ReviewWebRoot(string temp)
        {
            var www = NewProjects(temp);
            NewServer();
            int n = 0;
            Action<string, string, string, string[]> served = (what, content, root, files) =>
            {
                foreach (var source in new[] { NewDir(temp, files), Zip(temp, "w.zip", files) })
                {
                    var name = "web" + ++n;
                    var s = Look(source);
                    var res = Go(new ProjectImport.Options { Source = s, Name = name });
                    var site = Sites.ScanAll().FirstOrDefault(x => x.Name == name);
                    var expected = Path.Combine(www, name, root.Replace('/', Path.DirectorySeparatorChar)).TrimEnd(Path.DirectorySeparatorChar);
                    Check("web root: " + what + (s.IsZip ? " (zip)" : " (folder)"), s.ContentRoot == content && s.LooksLikeSite && site != null
                        && Path.GetFullPath(site.DocRoot) == expected, "'" + s.ContentRoot + "' " + (site == null ? "not listed" : site.DocRoot));
                }
            };
            served("Laravel in httpdocs with scripts next to it: httpdocs/public", "", "httpdocs/public",
                new[] { "httpdocs/artisan", "httpdocs/composer.json", "httpdocs/.env", "httpdocs/public/index.php", "scripts/x.php" });
            served("no page found: still the website folder, never the parent", "", "httpdocs",
                new[] { "httpdocs/composer.json", "httpdocs/.env", "scripts/x.php" });
            served("composer.json above: descends the same way", "", "httpdocs/public",
                new[] { "composer.json", "httpdocs/.env", "httpdocs/public/index.php" });
            served("only the website folder, with .env and public/", "httpdocs", "public",
                new[] { "httpdocs/.env", "httpdocs/composer.json", "httpdocs/public/index.php", "logs/a.log" });
            served("own pages above a folder of documents: the top", "", "",
                new[] { "home.php", ".htaccess", "inc/db.php", "docs/html/index.html" });
            served("a deep website folder next to private files: not the top", "", "site/httpdocs",
                new[] { ".env", "app/a.php", "site/httpdocs/index.php" });
        }

        static void ReviewSpace(string temp)
        {
            var www = NewProjects(temp);
            var server = NewServer();
            var big = new string('a', 20000);
            var plain = Path.Combine(temp, "big.sql");
            Touch(plain, big);
            var packed = Path.Combine(temp, "big.sql.gz");
            using (var gz = new GZipStream(File.Create(packed), CompressionMode.Compress))
            {
                var bytes = new byte[3000];
                new Random(1).NextBytes(bytes);
                gz.Write(bytes, 0, bytes.Length);
            }
            var zipDump = Zip(temp, "dump.zip", "big.sql=" + big);
            var src = NewDir(temp, "index.php");
            int n = 0;
            Func<string, string, long, string> run = (source, sql, free) =>
            {
                ProjectImport.FreeSpace = f => free;
                var s = Look(source);
                var name = "space" + ++n;
                return Catch(() => Go(new ProjectImport.Options { Source = s, Name = name, CreateDb = true, DbName = name, SqlFile = sql ?? s.SqlCandidates[0] }));
            };
            Func<string, bool> full = e => e != null && e.Contains("disk space");
            Check("space: a plain dump counts", full(run(src, plain, 10000)), "");
            Check("space: and fits when there is room", run(src, plain, 100000) == null, "");
            Check("space: a packed dump counts several times its size", full(run(src, packed, 12000)), "");
            Check("space: a dump in a .zip counts unpacked", full(run(src, zipDump, 10000)), "");
            var withDump = Zip(temp, "site.zip", "index.php", "db.sql=" + big);
            // the files, the copy taken out of the zip and the database; the projects can lie on a drive of their own here
            bool oneDrive = Path.GetPathRoot(Path.GetFullPath(www)).Equals(Path.GetPathRoot(Path.GetFullPath(Paths.Tmp)), StringComparison.OrdinalIgnoreCase);
            Check("space: a dump inside the zip counts twice" + (oneDrive ? " on top of the files" : ""), full(run(withDump, null, oneDrive ? 55000 : 35000)), "");
            Check("space: then it fits", run(withDump, null, 100000) == null, "");
            var inPlace = Path.Combine(www, "there");
            Put(inPlace, "index.php", "x");
            Check("space: a project that stays counts its dump", full(run(inPlace, plain, 10000)), "");
        }
    }
}
