using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Portly.Config;
using Portly.Core;
using Portly.Packages;
using Portly.Tools;

namespace Portly.CoreTests
{
    /// <summary>
    /// "My own files": SafeZip, ProjectConfig and ProjectImport. No database server: the import talks to a fake one.
    /// </summary>
    static partial class Program
    {
        static void Suite_ProjectImport()
        {
            var keepServer = ProjectImport.Db;
            var keepWp = ProjectImport.Wp;
            var keepFree = ProjectImport.FreeSpace;
            var keepRoot = Settings.Current.DocumentRoot;
            var temp = ToolsTemp();
            I18n.Load("en");
            try
            {
                Run("import safe zip", () => ImportSafeZip(temp));
                Run("import safe zip hostile", () => ImportHostileZip(temp));
                Run("import random damage", () => ImportFuzz(temp));
                Run("import names", ImportNames);
                Run("import wp-config", () => ImportWpConfig(temp));
                Run("import env", () => ImportEnv(temp));
                Run("import other config", () => ImportOtherConfig(temp));
                Run("import inspect", () => ImportInspect(temp));
                Run("import places", () => ImportPlaces(temp));
                Run("import run folder", () => ImportRunFolder(temp));
                Run("import run zip", () => ImportRunZip(temp));
                Run("import cancel and failure", () => ImportCancel(temp));
                Run("import in place", () => ImportInPlace(temp));
                Run("import wordpress address", () => ImportWordPress(temp));
                Run("import odd files", () => ImportOddFiles(temp));
                Run("import many files", () => ImportManyFiles(temp));
                Run("import stale", () => ImportStale(temp));
                Run("import project creator", () => ImportCreator(temp));
                Run("import wp runner", () => ImportWpRunner(temp));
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

        static void RemoveTree(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (var e in new DirectoryInfo(dir).GetFileSystemInfos())
                {
                    if (e.LinkTarget != null) { e.Delete(); continue; }
                    if (e is DirectoryInfo) RemoveTree(e.FullName);
                    else { e.Attributes = FileAttributes.Normal; e.Delete(); }
                }
                Directory.Delete(dir);
            }
            catch (Exception ex) { Console.WriteLine("  (not removed: " + ex.Message + ")"); }
        }

        // ------------------------------------------------------------------ a fake server

        class FakeServer : ProjectImport.Server
        {
            public bool Up = true;
            public readonly List<string> Dbs = new List<string>(), Users = new List<string>(), Calls = new List<string>();
            public Func<string, string, Action<long, long>, CancellationToken, SqlImport.ImportOptions, SqlImport.Result> OnImport;
            public string CreateError, UserError, Foreign;
            public int StaleDropped;

            public override bool Running { get { return Up; } }
            public override bool Exists(string name) { return Dbs.Contains(name, StringComparer.OrdinalIgnoreCase); }
            public override List<string> Databases() { return Dbs.ToList(); }
            public override string CreateNew(string name)
            {
                if (CreateError != null) return CreateError;
                if (Exists(name)) return "exists";
                Dbs.Add(name); Calls.Add("create " + name);
                return null;
            }
            public override string Drop(string name) { Dbs.Remove(name); Calls.Add("drop " + name); return null; }
            public override string CreateImportUser(string db, out string user, out string password)
            {
                user = "portly_imp_test"; password = "secret";
                if (UserError != null) return UserError;
                Users.Add(user);
                return null;
            }
            public override void DropImportUser(string user) { Users.Remove(user); Calls.Add("dropuser " + user); }
            public override void DropStaleImportUsers() { StaleDropped++; }
            public override string ForeignKind(string file) { Calls.Add("foreign " + File.ReadAllText(file)); return Foreign; }
            public override SqlImport.Result Import(string file, string database, Action<long, long> progress, CancellationToken ct, SqlImport.ImportOptions options)
            {
                Calls.Add("import " + database + " as " + options.User + (options.SingleDatabase ? " single" : "") + ": " + File.ReadAllText(file));
                progress(1, 2);
                return OnImport != null ? OnImport(file, database, progress, ct, options) : new SqlImport.Result { Ok = true };
            }
        }

        /// <summary>What happened to the server after the last "import".</summary>
        static string LastRun(FakeServer s)
        {
            return string.Join(";", s.Calls.Skip(s.Calls.FindLastIndex(c => c.StartsWith("import ")) + 1));
        }

        static FakeServer NewServer()
        {
            var s = new FakeServer();
            ProjectImport.Db = s;
            return s;
        }

        /// <summary>An empty projects folder and an empty sites.ini.</summary>
        static string NewProjects(string temp)
        {
            var d = Path.Combine(temp, "www-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(d);
            Settings.Current.DocumentRoot = d;
            File.WriteAllText(Paths.SitesFile, "");
            return d;
        }

        static string NewDir(string temp, params string[] files)
        {
            var d = Path.Combine(temp, "src-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(d);
            foreach (var f in files) Put(d, f, "x");
            return d;
        }

        static void Put(string dir, string file, string text) { Touch(Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)), text); }
        static string Get(string dir, string file) { return File.ReadAllText(Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar))); }
        static bool Has(string dir, string file) { return File.Exists(Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar))); }

        /// <summary>Everything in the projects folder, staging folders included.</summary>
        static string Listing(string root) { return string.Join(",", Directory.GetFileSystemEntries(root).Select(Path.GetFileName).OrderBy(x => x)); }

        static string Catch(Action a)
        {
            try { a(); return null; }
            catch (AggregateException ex) { return ex.InnerException.GetType().Name + ": " + ex.InnerException.Message; }
            catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
        }

        // ------------------------------------------------------------------ zips written byte by byte

        class Z
        {
            public string Name; public byte[] Data = new byte[0];
            public long? Declared; public uint? Crc; public ushort Flags; public uint Attributes;
            public Z(string name, string text = "x") { Name = name; Data = Encoding.UTF8.GetBytes(text); }
        }

        static uint Crc32(byte[] d)
        {
            uint c = 0xFFFFFFFF;
            foreach (var b in d) { c ^= b; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; }
            return ~c;
        }

        /// <summary>Stored entries, so that names, sizes, checksums and flags can be anything.</summary>
        static string RawZip(string temp, params Z[] entries)
        {
            var file = Path.Combine(temp, "raw-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".zip");
            using (var fs = File.Create(file))
            using (var w = new BinaryWriter(fs))
            {
                var offsets = new List<uint>();
                Action<Z> common = e =>
                {
                    var name = Encoding.UTF8.GetBytes(e.Name);
                    w.Write((ushort)20); w.Write((ushort)(e.Flags | 0x800)); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0x5821);
                    w.Write(e.Crc ?? Crc32(e.Data)); w.Write((uint)e.Data.Length); w.Write((uint)(e.Declared ?? e.Data.Length));
                    w.Write((ushort)name.Length); w.Write((ushort)0);
                };
                foreach (var e in entries)
                {
                    offsets.Add((uint)fs.Position);
                    w.Write(0x04034b50u);
                    common(e);
                    w.Write(Encoding.UTF8.GetBytes(e.Name)); w.Write(e.Data);
                }
                var central = (uint)fs.Position;
                for (int i = 0; i < entries.Length; i++)
                {
                    w.Write(0x02014b50u); w.Write((ushort)0x031E);
                    common(entries[i]);
                    w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0);
                    w.Write(entries[i].Attributes); w.Write(offsets[i]);
                    w.Write(Encoding.UTF8.GetBytes(entries[i].Name));
                }
                var size = (uint)fs.Position - central;
                w.Write(0x06054b50u); w.Write((ushort)0); w.Write((ushort)0);
                w.Write((ushort)entries.Length); w.Write((ushort)entries.Length); w.Write(size); w.Write(central); w.Write((ushort)0);
            }
            return file;
        }

        /// <summary>Extracts into a fresh folder two levels deep and returns the error (or null) and everything written.</summary>
        static string Unzip(string temp, string zip, out string dest, out List<string> skipped)
        {
            var box = NewDir(temp);
            var d = Path.Combine(box, "a", "dest");
            var s = new List<string>();
            var error = Catch(() => SafeZip.Extract(zip, "", d, s, null, CancellationToken.None));
            dest = d; skipped = s;
            var outside = Directory.Exists(box) ? Directory.GetFiles(box, "*", SearchOption.AllDirectories).Where(f => !PathRules.IsUnder(f, d)).ToList() : new List<string>();
            if (outside.Count > 0) return "WRITTEN OUTSIDE " + outside[0];
            return error;
        }

        static void ImportSafeZip(string temp)
        {
            string dest; List<string> skipped;
            var zip = RawZip(temp, new Z("site\\index.php", "a"), new Z("site/sub/b.txt", "bee"), new Z("site/empty/", ""), new Z("./site/c.txt", "c"),
                new Z("__MACOSX/._index.php"), new Z("site/.DS_Store"), new Z("site/Thumbs.db"), new Z("site/ş ğ.txt", "tr"), new Z("readme.txt"));
            var list = SafeZip.List(zip, CancellationToken.None);
            Check("zip list: '\\' is a separator, junk and folders are left out", string.Join("|", list.Select(e => e.Name)) == "site/index.php|site/sub/b.txt|site/c.txt|site/ş ğ.txt|readme.txt",
                string.Join("|", list.Select(e => e.Name)));
            Check("zip read", Encoding.UTF8.GetString(SafeZip.Read(zip, "site/sub/b.txt", 100)) == "bee" && SafeZip.Read(zip, "site/sub/b.txt", 2) == null && SafeZip.Read(zip, "nope", 9) == null);
            var error = Unzip(temp, zip, out dest, out skipped);
            Check("zip extract", error == null && Get(dest, "site/index.php") == "a" && Get(dest, "site/ş ğ.txt") == "tr" && Directory.Exists(Path.Combine(dest, "site", "empty"))
                && !Has(dest, "site/.DS_Store") && !Directory.Exists(Path.Combine(dest, "__MACOSX")) && skipped.Count == 0, error);
            var below = NewDir(temp);
            var total = 0L;
            SafeZip.Extract(zip, "site", below, skipped, n => total = n, CancellationToken.None);
            Check("zip extract below a folder", Has(below, "index.php") && Has(below, "sub/b.txt") && !Has(below, "readme.txt") && total == 1 + 3 + 1 + 2, total.ToString());
            var one = Path.Combine(temp, "one", "dump.sql");
            SafeZip.ExtractFile(zip, "site/sub/b.txt", one, null, CancellationToken.None);
            Check("zip extract one file", File.ReadAllText(one) == "bee");
            Check("zip extract into a folder that is not empty is refused", Catch(() => SafeZip.Extract(zip, "", below, skipped, null, CancellationToken.None)) != null);
            var cts = new CancellationTokenSource();
            cts.Cancel();
            var c = Catch(() => SafeZip.Extract(zip, "", NewDir(temp), new List<string>(), null, cts.Token));
            Check("zip extract cancel", c != null && c.StartsWith("OperationCanceled"), c);

            // made by the .NET writer: deflate
            var deflated = Path.Combine(temp, "deflated.zip");
            var big = new string('a', 500000);
            using (var z = ZipFile.Open(deflated, ZipArchiveMode.Create))
            using (var w = new StreamWriter(z.CreateEntry("big.txt").Open())) w.Write(big);
            error = Unzip(temp, deflated, out dest, out skipped);
            Check("zip deflate", error == null && Get(dest, "big.txt") == big, error);
        }

        static void ImportHostileZip(string temp)
        {
            string dest; List<string> skipped;
            Func<string, bool> unsafeName = name =>
            {
                var error = Unzip(temp, RawZip(temp, new Z("ok.txt"), new Z(name)), out dest, out skipped);
                var ok = error != null && error.Contains("unsafe file path") && !Directory.Exists(dest);
                if (!ok) Console.WriteLine("    " + name + ": " + error);
                return ok;
            };
            Check("zip: paths that point outside refuse the whole file", new[] { "../x", "..\\x", "a/../../x", "a\\..\\..\\x", "/abs", "\\abs", "C:/x", "C:\\x", "a:b", "x\0y", "a/..", "//server/share/x" }.All(unsafeName));
            Check("zip: unsafe folder entries too", unsafeName("../dir/"));
            var windows = new[] { "CON", "aux.txt", "a/nul", "com1.php", "LPT9.log", "trail.", "trail ", "dir./x", "a*b", "a?b", "tab\tx" };
            if (OS.IsWindows) Check("zip: Windows reserved names, trailing dots and spaces", windows.All(unsafeName));
            else
            {
                var error = Unzip(temp, RawZip(temp, new Z("aux.txt"), new Z("trail.")), out dest, out skipped);
                Check("zip: names only Windows cannot have are fine elsewhere", error == null && Has(dest, "aux.txt") && Has(dest, "trail."), error);
            }
            Check("zip: ordinary dotted names pass", SafeZip.SafeName("a/..b/...c/.htaccess", false) == "a/..b/...c/.htaccess" && SafeZip.SafeName("console.log", true) == "console.log"
                && SafeZip.SafeName("com10.txt", true) == "com10.txt" && SafeZip.SafeName("./a//b", true) == "a/b");

            var enc = Unzip(temp, RawZip(temp, new Z("secret.txt") { Flags = 1 }), out dest, out skipped);
            Check("zip: a password protected file is refused", enc != null && enc.Contains("cannot be read"), enc);
            var smaller = Unzip(temp, RawZip(temp, new Z("a.txt", "0123456789") { Declared = 3 }), out dest, out skipped);
            Check("zip: more data than declared", smaller != null && smaller.Contains("cannot be read"), smaller);
            var larger = Unzip(temp, RawZip(temp, new Z("a.txt", "0123") { Declared = 4000 }), out dest, out skipped);
            Check("zip: less data than declared", larger != null && larger.Contains("cannot be read"), larger);
            var crc = Unzip(temp, RawZip(temp, new Z("a.txt", "0123") { Crc = 1 }), out dest, out skipped);
            Check("zip: wrong checksum", crc != null && crc.Contains("cannot be read"), crc);
            // a bomb: a megabyte that declares ten bytes
            var bomb = Path.Combine(temp, "bomb.zip");
            using (var z = ZipFile.Open(bomb, ZipArchiveMode.Create))
            using (var w = z.CreateEntry("bomb").Open()) w.Write(new byte[1 << 20], 0, 1 << 20);
            var bytes = File.ReadAllBytes(bomb);
            for (int i = 0; i < bytes.Length - 30; i++)
                if (bytes[i] == 'P' && bytes[i + 1] == 'K' && bytes[i + 2] == 1 && bytes[i + 3] == 2) { BitConverter.GetBytes(10u).CopyTo(bytes, i + 24); break; }
            File.WriteAllBytes(bomb, bytes);
            var b = Unzip(temp, bomb, out dest, out skipped);
            Check("zip: a deflated entry larger than declared is stopped", b != null && b.Contains("cannot be read") && (!Has(dest, "bomb") || new FileInfo(Path.Combine(dest, "bomb")).Length <= 10), b);

            var garbage = Path.Combine(temp, "garbage.zip");
            File.WriteAllText(garbage, "this is not a zip file at all");
            var g = Catch(() => SafeZip.List(garbage, CancellationToken.None));
            Check("zip: garbage", g != null && g.Contains("cannot be read"), g);
            var whole = File.ReadAllBytes(RawZip(temp, new Z("a.txt", new string('q', 1000))));
            File.WriteAllBytes(garbage, whole.Take(whole.Length / 2).ToArray());
            g = Catch(() => SafeZip.List(garbage, CancellationToken.None));
            Check("zip: truncated", g != null && g.Contains("cannot be read"), g);

            var link = RawZip(temp, new Z("index.php"), new Z("public/storage", "/etc") { Attributes = 0xA1FF0000 });
            var e = Unzip(temp, link, out dest, out skipped);
            Check("zip: a symlink entry is never created", e == null && !Has(dest, "public/storage") && !Directory.Exists(Path.Combine(dest, "public", "storage"))
                && skipped.SequenceEqual(new[] { "public/storage" }) && SafeZip.List(link, CancellationToken.None).Single(x => x.Name == "public/storage").IsLink, e);

            var twice = Unzip(temp, RawZip(temp, new Z("A.txt", "first"), new Z("a.txt", "second")), out dest, out skipped);
            if (OS.IsLinux) Check("zip: names differing by case are two files on Linux", twice == null && skipped.Count == 0 && Get(dest, "a.txt") == "second");
            else Check("zip: names differing by case, the first wins", twice == null && Get(dest, "A.txt") == "first" && skipped.SequenceEqual(new[] { "a.txt" }), twice);
            var same = Unzip(temp, RawZip(temp, new Z("a.txt", "first"), new Z("a.txt", "second")), out dest, out skipped);
            Check("zip: the same name twice", same == null && Get(dest, "a.txt") == "first" && skipped.Count == 1, same);
            var clash = Unzip(temp, RawZip(temp, new Z("a", "file"), new Z("a/b", "below"), new Z("a/c/d", "deeper")), out dest, out skipped);
            Check("zip: a file, then a folder of its name", clash == null && Get(dest, "a") == "file" && skipped.Count == 2, clash + " " + string.Join(",", skipped));
            clash = Unzip(temp, RawZip(temp, new Z("a", "file"), new Z("a/", "")), out dest, out skipped);
            Check("zip: a folder entry and a file of one name", clash == null && Directory.Exists(Path.Combine(dest, "a")) && skipped.SequenceEqual(new[] { "a" }), clash);
            clash = Unzip(temp, RawZip(temp, new Z("a/b", "below"), new Z("a", "file")), out dest, out skipped);
            Check("zip: a folder, then a file of its name", clash == null && Get(dest, "a/b") == "below" && skipped.SequenceEqual(new[] { "a" }), clash);
            var longName = Unzip(temp, RawZip(temp, new Z(new string('n', 300) + ".txt"), new Z("ok.txt")), out dest, out skipped);
            Check("zip: a name too long for the file system", longName == null ? Has(dest, "ok.txt") && skipped.Count == 1 : longName.Length > 0, longName ?? "skipped");
        }

        /// <summary>Damaged zips and settings files end with a message or a result, never with a crash or a write outside.</summary>
        static void ImportFuzz(string temp)
        {
            var good = File.ReadAllBytes(RawZip(temp, new Z("index.php", "<?php echo 1;"), new Z("a/b.txt", new string('b', 200)), new Z("a/c/", "")));
            var file = Path.Combine(temp, "fuzz.zip");
            var random = new Random(12345);
            var odd = new List<string>();
            var box = NewDir(temp);
            for (int i = 0; i < 1500; i++)
            {
                var bytes = (byte[])good.Clone();
                for (int k = random.Next(1, 6); k > 0; k--) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                File.WriteAllBytes(file, bytes);
                var dest = Path.Combine(box, "d" + i, "in");
                var s = ProjectImport.Inspect(file, CancellationToken.None);
                try { SafeZip.Extract(file, "", dest, new List<string>(), null, CancellationToken.None); }
                catch (Exception ex) { if (ex.GetType() != typeof(Exception) && !(ex is IOException)) odd.Add(i + " " + ex.GetType().Name + " " + ex.Message); }
                if (Directory.GetFileSystemEntries(box).Any(e => !Directory.Exists(e)) || Directory.Exists(Path.Combine(box, "d" + i)) && Directory.GetFiles(Path.Combine(box, "d" + i)).Length > 0) odd.Add(i + " outside");
            }
            Check("1500 damaged zips", odd.Count == 0, string.Join("; ", odd.Take(5)));

            var pieces = new[] { "<?php", "?>", "define(", "'DB_NAME'", "\"", "'", ",", ")", "/*", "*/", "//", "#", "\\", "$x", "<<<A\n", "A;\n", "\n", "\r\n", "DB_DATABASE=", "DB_USERNAME", "=", "export ", " ", "ş", ";", "DATABASE_URL=", "mysql://" };
            var dir = NewDir(temp);
            var failed = "";
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < 1500 && failed == ""; i++)
            {
                var text = string.Concat(Enumerable.Range(0, random.Next(1, 60)).Select(x => pieces[random.Next(pieces.Length)]));
                var name = new[] { "wp-config.php", ".env", "config.php" }[i % 3];
                foreach (var n in new[] { "wp-config.php", ".env", "config.php" }) File.Delete(Path.Combine(dir, n));
                Put(dir, name, i % 3 == 0 ? "<?php " + text : text);
                try
                {
                    var c = ProjectConfig.Detect(dir);
                    c.Matches(dir, "a", "root", "", 3306);
                    if (!c.CanPatch) continue;
                    string backup;
                    var before = File.ReadAllBytes(Path.Combine(dir, name));
                    var err = c.Patch(dir, "db", "root", "p$'\\", 3306, null, Path.Combine(temp, "backup", "fuzz"), out backup);
                    if (err != null && !File.ReadAllBytes(Path.Combine(dir, name)).SequenceEqual(before)) failed = "changed after an error: " + text;
                }
                catch (Exception ex) { failed = ex.GetType().Name + " " + ex.Message + " in " + text; }
            }
            Check("1500 broken settings files", failed == "" && clock.Elapsed.TotalSeconds < 120, failed + " " + clock.Elapsed.TotalSeconds.ToString("0.0") + " s");
        }

        // ------------------------------------------------------------------ names

        static void ImportNames()
        {
            Func<string, string, bool> name = (path, want) =>
            {
                var got = ProjectImport.SuggestName(path);
                if (got != want) Console.WriteLine("    " + path + " -> '" + got + "', wanted '" + want + "'");
                return got == want && (got == "" || Sites.IsValidName(got));
            };
            Check("suggest name", name(@"C:\x\Benim Sitem\public_html", "benim-sitem") & name("/home/me/Şirket İçin Çözüm Ağı.zip", "sirket-icin-cozum-agi")
                & name("/a/IŞIK/httpdocs/", "isik") & name(@"C:\shop (1).zip", "shop") & name("/x/example.com.tr/public_html", "example.com.tr")
                & name("/x/kleopatra.net.tr.zip", "kleopatra.net.tr") & name("/x/shop.backup.2024", "shop-backup-2024") & name("/x/.hidden", "hidden")
                & name("/dl/shop/www/html", "shop") & name("/x/___", "x") & name("public_html", "") & name("", "") & name("C:\\", "") & name("/x/日本", "x")
                & name("/x/" + new string('a', 80), new string('a', 63)) & name("/x/Café Müller", "cafe-muller") & name("/x/a..b", "a-b"));
            var dbs = new[] { "shop", "SHOP_2", new string('a', 64) };
            Check("free db name", ProjectImport.FreeDbName("blog", dbs) == "blog" && ProjectImport.FreeDbName("Shop", dbs) == "Shop_3"
                && ProjectImport.FreeDbName("mysql", dbs) == "mysql_2" && ProjectImport.FreeDbName(new string('a', 70), dbs) == new string('a', 62) + "_2"
                && ProjectImport.FreeDbName("x", null) == "x");
        }

        // ------------------------------------------------------------------ settings files

        static byte[] B(string s) { return Encoding.UTF8.GetBytes(s); }

        const string Wp = "<?php\r\n// define( 'DB_NAME', 'commented' );\r\n# define('DB_USER','x');\r\n/*\r\ndefine('DB_HOST', 'old');\r\n*/\r\n"
            + "define( 'DB_NAME', 'live_shop' );\r\ndefine(\"DB_USER\", \"live_user\");\r\ndefine( 'DB_PASSWORD' , 'p\\'a\\\\ss' ); // it's secret\r\n"
            + "define('DB_HOST','localhost');\r\ndefine('AUTH_KEY', '//#/*ş');\r\n$table_prefix = 'wp_';\r\n";

        static void ImportWpConfig(string temp)
        {
            var dir = NewDir(temp);
            var file = Path.Combine(dir, "wp-config.php");
            var original = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(B(Wp)).Concat(new byte[] { (byte)'/', (byte)'/', 0xFE, 0xF0, 0x85, 0xA0 }).ToArray();
            File.WriteAllBytes(file, original);
            var c = ProjectConfig.Detect(dir);
            Check("wp detect", c.Kind == "wordpress" && c.File == "wp-config.php" && c.DbName == "live_shop" && c.DbUser == "live_user" && c.DbHost == "localhost"
                && c.CanPatch && c.Line == 7 && c.Engine == "MySQL", c.Kind + " " + c.DbName + " " + c.Line + " " + c.CanPatch);
            Check("wp matches compares the decoded values", !c.Matches(dir, "live_shop", "live_user", "x", 3306)
                && c.Matches(dir, "live_shop", "live_user", "p'a\\ss", 3306) == OS.IsWindows && !c.Matches(dir, "live_shop", "live_user", "p'a\\ss", 3307));

            var backupDir = Path.Combine(temp, "backup", "wp");
            string backup;
            var password = "q'w\\e$r\"t{$x}ğ";
            var err = c.Patch(dir, "shop", "root", password, 13421, "https://shop.portly", backupDir, out backup);
            var after = File.ReadAllBytes(file);
            var expected = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(B(Wp
                .Replace("'live_shop'", "'shop'").Replace("\"live_user\"", "\"root\"").Replace("'p\\'a\\\\ss'", "'q\\'w\\\\e$r\"t{$x}ğ'").Replace("'localhost'", "'127.0.0.1:13421'")))
                .Concat(new byte[] { (byte)'/', (byte)'/', 0xFE, 0xF0, 0x85, 0xA0 }).ToArray();
            Check("wp patch changes the values only, byte for byte", err == null && after.SequenceEqual(expected), err ?? Encoding.UTF8.GetString(after));
            Check("wp patch keeps the original in the backup folder", backup != null && PathRules.IsUnder(backup, backupDir) && File.ReadAllBytes(backup).SequenceEqual(original));
            Check("wp patched file matches", ProjectConfig.Detect(dir).Matches(dir, "shop", "root", password, 13421));

            // double quotes: the password may not become a variable
            Put(dir, "wp-config.php", "<?php\ndefine(\"DB_NAME\",\"a\");define(\"DB_USER\",\"b\");define(\"DB_PASSWORD\",\"\");define(\"DB_HOST\",\"c\");");
            c = ProjectConfig.Detect(dir);
            err = c.Patch(dir, "shop", "root", password, 3306, null, backupDir, out backup);
            Check("wp double quotes escaped", err == null && Get(dir, "wp-config.php").Contains("\"q'w\\\\e\\$r\\\"t{\\$x}ğ\"") && Get(dir, "wp-config.php").Contains("\"127.0.0.1\""), err ?? Get(dir, "wp-config.php"));

            Func<string, ProjectConfig> of = body => { Put(dir, "wp-config.php", "<?php\n" + body); return ProjectConfig.Detect(dir); };
            var rest = "define('DB_USER','u');define('DB_PASSWORD','p');define('DB_HOST','h');";
            Check("wp getenv cannot be patched", !of("define('DB_NAME', getenv('DB'));" + rest).CanPatch);
            Check("wp variable cannot be patched", !of("define('DB_NAME', $db);" + rest).CanPatch);
            Check("wp concatenation cannot be patched", !of("define('DB_NAME', 'a' . $x);" + rest).CanPatch);
            Check("wp interpolation cannot be patched", !of("define('DB_NAME', \"a$x\");" + rest).CanPatch);
            Check("wp two definitions cannot be patched", !of("if ($local) define('DB_NAME','a'); else define('DB_NAME','b');" + rest).CanPatch);
            Check("wp const cannot be patched", !of("const DB_NAME = 'a';" + rest).CanPatch);
            Check("wp a missing key cannot be patched", !of("define('DB_NAME','a');define('DB_USER','u');define('DB_PASSWORD','p');").CanPatch);
            Check("wp defined() || define() is one definition", of("defined('DB_NAME') || define('DB_NAME','a');" + rest).CanPatch);
            Check("wp define inside a string is not a definition", of("$help = \"define('DB_NAME','zz')\"; $h2 = <<<TXT\ndefine('DB_NAME','yy');\nTXT;\ndefine('DB_NAME','a');" + rest).DbName == "a"
                && ProjectConfig.Detect(dir).CanPatch);
            Check("wp other functions ending in define are not it", of("$o->define('DB_NAME','m'); Foo::define('DB_NAME','n'); mydefine('DB_NAME','o'); define('DB_NAME','a');" + rest).CanPatch);
            Check("wp a comment ends at ?>", of("// define('DB_NAME','no') ?> define('DB_NAME','html') <?php define('DB_NAME','a');" + rest).DbName == "a");
            Check("wp unfinished comment or string does not crash", of("define('DB_NAME','a'); /* open").DbName == "a" && of("define('DB_NAME','a'); $x = 'open\\").DbName == "a");

            // read-only file
            of("define('DB_NAME','a');" + rest);
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
            c = ProjectConfig.Detect(dir);
            err = c.Patch(dir, "shop", "root", "", 3306, null, backupDir, out backup);
            Check("wp read-only file is patched and stays read-only", err == null && Get(dir, "wp-config.php").Contains("'shop'") && (File.GetAttributes(file) & FileAttributes.ReadOnly) != 0, err);
            File.SetAttributes(file, FileAttributes.Normal);

            // the backup cannot be written: nothing changes
            of("define('DB_NAME','a');" + rest);
            var notFolder = Path.Combine(temp, "a-file");
            Touch(notFolder);
            var before = Get(dir, "wp-config.php");
            err = ProjectConfig.Detect(dir).Patch(dir, "shop", "root", "", 3306, null, notFolder, out backup);
            Check("wp no backup, no change", err != null && backup == null && Get(dir, "wp-config.php") == before, err);

            File.WriteAllBytes(file, Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("<?php define('DB_NAME','a');" + rest)).ToArray());
            Check("wp UTF-16 is not patched", !ProjectConfig.Detect(dir).CanPatch);
        }

        static void ImportEnv(string temp)
        {
            var dir = NewDir(temp);
            var text = "APP_KEY=base64:x\r\nAPP_URL=https://live.example.com   # live\r\nDB_CONNECTION=mysql\r\n#DB_HOST=commented\r\nDB_HOST=db.live\r\n"
                + "export DB_PORT=3306\r\nDB_DATABASE=\"live\" # name\r\nDB_USERNAME='u'\r\nPRIVATE=\"line one\r\nDB_PASSWORD=inside-a-value\r\n\"\r\nDB_PASSWORD=\"a\\\"b\\\\c\\$d\"\r\nTEXT=ş #x\r\n";
            Put(dir, ".env", text);
            var c = ProjectConfig.Detect(dir);
            Check("env detect", c.Kind == "env" && c.File == ".env" && c.DbName == "live" && c.DbUser == "u" && c.DbHost == "db.live" && c.CanPatch && c.Line == 7, c.DbName + " " + c.Line + " " + c.CanPatch);
            Check("env matches compares the decoded values", !c.Matches(dir, "live", "u", "a\"b\\c$d", 3306));   // the host is elsewhere
            string backup;
            var err = c.Patch(dir, "shop", "root", "", 3306, "https://shop.portly", Path.Combine(temp, "backup", "env"), out backup);
            var want = text.Replace("APP_URL=https://live.example.com", "APP_URL=https://shop.portly").Replace("DB_HOST=db.live", "DB_HOST=127.0.0.1")
                .Replace("DB_DATABASE=\"live\"", "DB_DATABASE=\"shop\"").Replace("DB_USERNAME='u'", "DB_USERNAME='root'").Replace("DB_PASSWORD=\"a\\\"b\\\\c\\$d\"", "DB_PASSWORD=\"\"");
            Check("env patch keeps everything else", err == null && Get(dir, ".env") == want, err ?? Get(dir, ".env"));
            Check("env patched matches", ProjectConfig.Detect(dir).Matches(dir, "shop", "root", "", 3306));

            foreach (var password in new[] { "simple", "with space", "do$lar", "ba\\ck", "qu\"ote", "apo'strophe", "a'b\"c$d\\e", "#hash", "ğüş", "x # y", "" })
            {
                Put(dir, ".env", "DB_DATABASE=a\nDB_USERNAME=b\nDB_PASSWORD=\n");
                c = ProjectConfig.Detect(dir);
                err = c.Patch(dir, "shop", "root", password, 13421, null, Path.Combine(temp, "backup", "env2"), out backup);
                var ok = err == null && ProjectConfig.Detect(dir).Matches(dir, "shop", "root", password, 13421);
                Check("env password round trip: " + password, ok, err ?? Get(dir, ".env"));
            }
            Check("env missing host and port are added after the database", Get(dir, ".env") == "DB_DATABASE=shop\nDB_HOST=127.0.0.1\nDB_PORT=13421\nDB_USERNAME=root\nDB_PASSWORD=\n", Get(dir, ".env"));
            Put(dir, ".env", "DB_DATABASE=a\r\nDB_USERNAME=b");
            err = ProjectConfig.Detect(dir).Patch(dir, "shop", "root", "pw", 3306, "https://shop.portly", Path.Combine(temp, "backup", "env3"), out backup);
            Check("env no newline at the end, port 3306 not added, APP_URL not added", err == null && Get(dir, ".env") == "DB_DATABASE=shop\r\nDB_HOST=127.0.0.1\r\nDB_PASSWORD=pw\r\nDB_USERNAME=root"
                || err == null && Get(dir, ".env") == "DB_DATABASE=shop\nDB_HOST=127.0.0.1\nDB_PASSWORD=pw\nDB_USERNAME=root", err ?? Get(dir, ".env").Replace("\r", "\\r").Replace("\n", "\\n"));

            Func<string, ProjectConfig> of = body => { Put(dir, ".env", body); return ProjectConfig.Detect(dir); };
            const string two = "DB_DATABASE=a\nDB_USERNAME=b\n";
            Check("env duplicate key", !of(two + "DB_DATABASE=c\n").CanPatch);
            Check("env variable reference", !of(two + "DB_PASSWORD=${SECRET}\n").CanPatch);
            Check("env without DB_USERNAME (another convention)", !of("DB_DATABASE=a\nDB_USER=b\n").CanPatch);
            Check("env unclosed quote", !of(two + "DB_PASSWORD=\"abc\n").CanPatch);
            Check("env text after the closing quote", !of(two + "DB_PASSWORD=\"a\"b\n").CanPatch);
            Check("env UTF-8 BOM first line", of("\uFEFFDB_DATABASE=a\nDB_USERNAME=b\n").CanPatch);
            c = of("DB_CONNECTION=pgsql\n" + two);
            Check("env PostgreSQL", c.Engine == "PostgreSQL" && !c.CanPatch && c.Kind == "env", c.Engine);
            c = of("DB_CONNECTION=sqlite\nDB_DATABASE=/var/x.sqlite\n");
            Check("env SQLite", c.Engine == "SQLite" && !c.CanPatch && c.DbName == "");
            c = of("DATABASE_URL=\"mysql://app:s3cret@db.host:3306/app_db?serverVersion=8\"\n");
            Check("env DATABASE_URL (Symfony) is shown, not changed", c.Kind == "other" && !c.CanPatch && c.DbName == "app_db" && c.DbUser == "app" && c.DbHost == "db.host" && c.Engine == "MySQL", c.DbName + " " + c.DbUser + " " + c.DbHost);
            Check("env DATABASE_URL wins over the single keys", of(two + "DB_URL=mysql://x@y/z\n").Kind == "other");
            Check("env empty DATABASE_URL does not", of(two + "DATABASE_URL=\n").CanPatch);
            Check("env postgres url", of("DATABASE_URL=\"postgresql://a:b@h:5432/d\"\n").Engine == "PostgreSQL");
            Check("env without database keys is not a database config", of("APP_NAME=x\n").Kind == "");
            Put(dir, ".env.local", "DB_DATABASE=local\n");
            c = of(two);
            Check("env .env.local wins and is not changed", c.File == ".env.local" && !c.CanPatch && c.Kind == "other", c.File + " " + c.Kind);
        }

        static void ImportOtherConfig(string temp)
        {
            Func<string, string, ProjectConfig> of = (file, body) => { var d = NewDir(temp); Put(d, file, body); return ProjectConfig.Detect(d); };
            var c = of("config.php", "<?php\nif (x) {}\n// $dbname = 'no';\ndefine('DB_HOSTNAME', 'localhost');\ndefine('DB_USERNAME', 'oc');\ndefine('DB_DATABASE', 'opencart');\n");
            Check("OpenCart config.php", c.Kind == "other" && c.File == "config.php" && c.Line == 6 && c.DbName == "opencart" && c.DbUser == "oc" && c.DbHost == "localhost" && !c.CanPatch, c.DbName + " " + c.Line);
            c = of("src/config.php", "<?php\n$config['db']['host'] = 'localhost';\n$config['db']['username'] = 'xf';\n$config['db']['dbname'] = 'xenforo';\n");
            Check("XenForo src/config.php", c.File == "src/config.php" && c.DbName == "xenforo" && c.DbUser == "xf" && c.Line == 4, c.File + " " + c.DbName);
            c = of("app/config/parameters.php", "<?php return array('parameters' => array('database_host' => '127.0.0.1', 'database_name' => 'presta', 'database_user' => 'p'));");
            Check("PrestaShop parameters", c.DbName == "presta" && c.DbUser == "p" && c.DbHost == "127.0.0.1", c.DbName);
            c = of("baglan.php", "<?php\n$db = mysqli_connect(\"localhost\", \"root\", \"\", \"eski_site\");\n");
            Check("mysqli_connect literal", c.DbName == "eski_site" && c.Line == 2, c.DbName);
            Check("PDO dsn", of("db.php", "<?php new PDO('mysql:host=localhost;dbname=pdo_db', 'u', '');").DbName == "pdo_db");
            Check("sample config is not read", of("config-sample.php", "<?php $dbname='x';").Kind == "");
            Check("SQLite file", of("database/app.sqlite", "x").Engine == "SQLite");
            Check("nothing", of("index.php", "<?php echo 1;").Kind == "");
        }

        // ------------------------------------------------------------------ looking at the source

        static string Zip(string temp, string name, params string[] files)
        {
            var file = Path.Combine(temp, Guid.NewGuid().ToString("N").Substring(0, 6), name);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            using (var z = ZipFile.Open(file, ZipArchiveMode.Create))
                foreach (var f in files)
                {
                    var i = f.IndexOf('=');
                    using (var w = new StreamWriter(z.CreateEntry(i < 0 ? f : f.Substring(0, i)).Open())) w.Write(i < 0 ? "x" : f.Substring(i + 1));
                }
            return file;
        }

        static ProjectImport.Source Look(string path) { return ProjectImport.Inspect(path, CancellationToken.None); }

        static void ImportInspect(string temp)
        {
            NewProjects(temp);
            Action<string, string, string[]> layout = (name, root, files) =>
            {
                var zip = Look(Zip(temp, "shop.zip", files));
                var dir = NewDir(temp, files);
                var folder = Look(dir);
                Check(name + " (zip)", zip.Problem == null && zip.ContentRoot == root, zip.ContentRoot + " " + zip.Problem);
                Check(name + " (folder)", folder.Problem == null && folder.ContentRoot == root && folder.Files == zip.Files && folder.Bytes == zip.Bytes,
                    folder.ContentRoot + " " + folder.Files + "/" + zip.Files + " " + folder.Bytes + "/" + zip.Bytes + " " + folder.Problem);
            };
            layout("plain site", "", new[] { "index.php", "css/a.css" });
            layout("public_html copy with subfolder www", "", new[] { "index.php", "www/index.php" });
            layout("Laravel tree", "", new[] { "artisan", "composer.json", "public/index.php", "app/x.php", "storage/logs/a.log" });
            layout("wrapping folder", "shop-main", new[] { "shop-main/index.php", "shop-main/a.js", "shop.sql" });
            layout("two wrapping folders", "a/b", new[] { "a/b/index.php", "a/b/x.css" });
            layout("cPanel backup", "backup-1/homedir/public_html", new[] { "backup-1/homedir/public_html/index.php", "backup-1/homedir/mail/x", "backup-1/mysql/shop.sql", "backup-1/homedir/.ssh/id_rsa", "backup-1/version" });
            layout("cPanel home folder", "public_html", new[] { "public_html/index.php", "mail/box", "logs/a", "etc/x" });
            layout("Plesk", "httpdocs", new[] { "httpdocs/index.php", "logs/a", "error_docs/404.html" });
            layout("DirectAdmin", "domains/example.com/public_html", new[] { "domains/example.com/public_html/index.html", "imap/x", "domains/example.com/private_html/a" });
            layout("custom app: logs and public_html, everything is copied", "", new[] { "public_html/index.php", "includes/db.php", "logs/a", "etc/x" });
            layout("htdocs with lib next to it: both", "", new[] { "htdocs/index.php", "lib/db/connect.php" });
            layout("httpdocs with a sibling in a wrapper: the wrapper", "shop", new[] { "shop/httpdocs/index.php", "shop/app/boot.php", "readme.txt" });
            layout("Plesk vhost: only httpdocs", "httpdocs", new[] { "httpdocs/index.php", "logs/x.php", "conf/y.php", "error_docs/404.php" });
            layout("public_html with app in a plain folder", "", new[] { "public_html/index.php", "app/boot.php" });
            layout("www with .env next to it", "", new[] { "www/index.php", ".env" });
            layout("htdocs with a php file next to it", "", new[] { "htdocs/index.php", "config.php" });
            layout("htdocs with pictures next to it: only htdocs", "htdocs", new[] { "htdocs/index.php", "design/a.psd" });
            layout("XAMPP folder: only htdocs", "htdocs", new[] { "htdocs/index.php", "apache/x", "php/pear/x.php", "mysql/x" });
            layout("www next to public_html is the same site", "public_html", new[] { "public_html/index.php", "www/index.php", ".cpanel/x", "mail/x" });

            var home = new[] { "public_html/index.php", "app/boot.php", "config/db.php", ".ssh/id_rsa", ".cpanel/x", "mail/box", "secret.env", ".env", "composer.json" };
            foreach (var source in new[] { Zip(temp, "home.zip", home), NewDir(temp, home) })
            {
                var h = Look(source);
                Check("cPanel home with an app: only the website folder, never mail or keys" + (h.IsZip ? " (zip)" : " (folder)"),
                    h.Problem == null && h.ContentRoot == "public_html" && h.Files == 1 && h.LeftOut.SequenceEqual(new[] { ".env", "app/", "composer.json", "config/" }),
                    h.Problem + " " + h.ContentRoot + " " + h.Files + " " + string.Join(",", h.LeftOut));
                var server = NewServer();
                var www = Settings.Current.DocumentRoot;
                var done = Go(new ProjectImport.Options { Source = h, Name = "home" + (h.IsZip ? "z" : "f") });
                Check("cPanel home: the result says what was left out", done.Notes.Any(n => n.Contains("app/, composer.json")) && done.Text.Contains("app/")
                    && Listing(Path.Combine(www, done.SiteName)) == "index.php", done.Text);
            }
            var two = new[] { "domains/a.com/public_html/index.php", "domains/b.com/public_html/index.php", "imap/x" };
            foreach (var h in new[] { Look(Zip(temp, "da.zip", two)), Look(NewDir(temp, two)) })
                Check("two domains in an account: refused, not copied whole", h.Problem != null && h.Problem.Contains("domains/a.com/public_html") && h.Problem.Contains("b.com"), h.Problem + " " + h.ContentRoot);
            var none = Look(Zip(temp, "n.zip", "mail/x", ".ssh/id_rsa", "public_html/readme.txt"));
            Check("account without a website: refused", none.Problem == I18n.T("project.own.badHostingNone"), none.Problem + " " + none.ContentRoot);

            // the settings file is found, and the web folder served, in the layouts that are copied whole
            Func<string[], ProjectImport.Source> make = files =>
            {
                var d = NewDir(temp);
                foreach (var f in files) { var i = f.IndexOf('='); Put(d, i < 0 ? f : f.Substring(0, i), i < 0 ? "x" : f.Substring(i + 1)); }
                return Look(d);
            };
            var live = "=<?php define('DB_NAME','n');define('DB_USER','u');define('DB_PASSWORD','p');define('DB_HOST','h');";
            var k = make(new[] { "htdocs/index.php", "lib/a.php", "htdocs/wp-config.php" + live });
            Check("htdocs+lib: wp-config inside htdocs", k.Config.File == "htdocs/wp-config.php" && k.Config.CanPatch, k.Config.File);
            k = make(new[] { "htdocs/index.php", "lib/config.php=<?php $dbname='libdb';" });
            Check("htdocs+lib: settings in lib", k.Config.File == "lib/config.php" && k.Config.DbName == "libdb", k.Config.File);
            k = make(new[] { "httpdocs/index.php", "httpdocs/includes/config.php=<?php $dbname='inner';" });
            Check("httpdocs only: settings below it", k.ContentRoot == "httpdocs" && k.Config.DbName == "inner", k.Config.File);
            k = make(new[] { "www/index.php", ".env=DB_DATABASE=a\nDB_USERNAME=b\n" });
            Check("www+.env: .env at the top", k.Config.Kind == "env" && k.Config.File == ".env" && k.Config.CanPatch, k.Config.Kind);
            k = make(new[] { "htdocs/index.php", "lib/a.php", "htdocs/.env=DB_DATABASE=a\nDB_USERNAME=b\n" });
            Check(".env inside the website folder", k.Config.File == "htdocs/.env" && k.Config.CanPatch, k.Config.File);
            var www2 = Settings.Current.DocumentRoot;
            NewServer();
            var res = Go(new ProjectImport.Options { Source = k, Name = "htlib", CreateDb = true, DbName = "htlib", PatchConfig = true });
            var site = Sites.ScanAll().FirstOrDefault(x => x.Name == "htlib");
            Check("htdocs+lib: both copied, htdocs served, .env patched", site != null && site.DocRoot == Path.Combine(www2, "htlib", "htdocs") && Has(Path.Combine(www2, "htlib"), "lib/a.php")
                && res.PatchedFile == "htdocs/.env" && Get(Path.Combine(www2, "htlib"), "htdocs/.env").Contains("DB_DATABASE=htlib"), res.Text);
            var upper = make(new[] { "HTDOCS/index.php", "lib/a.php" });
            res = Go(new ProjectImport.Options { Source = upper, Name = "upper" });
            site = Sites.ScanAll().FirstOrDefault(x => x.Name == "upper");
            Check("web folder spelled in capitals: served as it is spelled", site != null && site.DocRoot == Path.Combine(www2, "upper", "HTDOCS"), site == null ? "not listed" : site.DocRoot);

            var cpanel = Look(Zip(temp, "u.zip", "homedir/public_html/index.php", "homedir/mail/1", "mysql/big.sql=aaaaaaaaaa", "mysql/small.sql.gz=a", "mysql/x.tar.gz", "homedir/public_html/install/schema.sql=aaaaaaaaaaaaaaaaaaaa", "homedir/public_html/vendor/v.sql"));
            Check("sql candidates: largest first, installer schemas last", cpanel.SqlCandidates.SequenceEqual(new[] { "mysql/big.sql", "mysql/small.sql.gz", "homedir/public_html/install/schema.sql" }), string.Join(",", cpanel.SqlCandidates));
            var named = Look(Zip(temp, "u.zip", "index.php", "config.php=<?php $dbname = 'shopdb';", "a.sql=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "database/shopdb.sql=a"));
            Check("sql candidates: named like the configured database first", named.SqlCandidates[0] == "database/shopdb.sql" && named.Config.DbName == "shopdb", string.Join(",", named.SqlCandidates));
            var dir = NewDir(temp, "backup/public_html/index.php", "backup/mail/x", "backup/dump.sql");
            var f = Look(dir);
            Check("folder sql candidates are full paths", f.SqlCandidates.Count == 1 && File.Exists(f.SqlCandidates[0]), string.Join(",", f.SqlCandidates));
            var z = Look(Zip(temp, "Benim Site.zip", "public_html/wp-config.php=<?php define('DB_NAME','w');", "public_html/index.php", "logs/x"));
            Check("zip: config found below the website folder, name suggested", z.Config.Kind == "wordpress" && z.Config.DbName == "w" && z.SuggestedName == "benim-site" && z.LooksLikeSite, z.Config.Kind + " " + z.SuggestedName);
            Check("no index: not a site", !Look(NewDir(temp, "a.txt", "img/x.png")).LooksLikeSite && !Look(Zip(temp, "a.zip", "a.txt")).LooksLikeSite);
            Check("htdocs next to composer.json is found as web root", Look(NewDir(temp, "composer.json", "htdocs/index.php")).LooksLikeSite);

            Check("empty folder", Look(NewDir(temp)).Problem == I18n.T("project.own.badEmpty"));
            Check("empty zip", Look(Zip(temp, "e.zip")).Problem == I18n.T("project.own.badEmpty"));
            Check("junk only", Look(NewDir(temp, ".DS_Store", "__MACOSX/x")).Problem == I18n.T("project.own.badEmpty"));
            Check("missing path", Look(Path.Combine(temp, "nothing-here")).Problem != null);
            Check("empty and odd paths do not crash", Look("").Problem != null && Look("\0").Problem != null && Look(null).Problem != null);
            var txt = Path.Combine(temp, "x.rar");
            Touch(txt);
            Check("not a zip file", Look(txt).Problem != null);
            var bad = Look(RawZip(temp, new Z("../evil")));
            Check("unsafe zip is a problem of the source", bad.Problem != null && bad.Problem.Contains("unsafe"), bad.Problem);
            var cts = new CancellationTokenSource();
            cts.Cancel();
            var c = Catch(() => ProjectImport.Inspect(dir, cts.Token));
            Check("inspect cancel", c != null && c.StartsWith("OperationCanceled"), c);
        }

        static void ImportPlaces(string temp)
        {
            var www = NewProjects(temp);
            Put(www, "shop/index.php", "x");
            Put(www, "shop/sub/index.php", "x");
            Put(www, "clients/acme/index.php", "x");
            Put(www, "clients/acme/deep/index.php", "x");
            Put(www, ".hidden/index.php", "x");
            Put(www, "plesk/httpdocs/index.php", "x");
            Check("projects folder itself", Look(www).Problem == I18n.T("project.own.badRoot"));
            Check("trailing separator and '..' are the same folder", Look(www + Path.DirectorySeparatorChar).Problem == I18n.T("project.own.badRoot")
                && Look(Path.Combine(www, "shop", "..")).Problem == I18n.T("project.own.badRoot"));
            Check("a parent of the projects folder", Look(temp).Problem == I18n.T("project.own.badRoot"));
            var s = Look(Path.Combine(www, "shop"));
            Check("a project stays where it is", s.Problem == null && s.InPlace && s.InPlaceSite == "shop" && s.SuggestedName == "shop" && s.ContentRoot == "", s.Problem);
            s = Look(Path.Combine(www, "clients", "acme"));
            Check("a project in a group stays where it is", s.InPlace && s.InPlaceSite == "clients/acme" && s.SuggestedName == "acme", s.Problem + " " + s.InPlaceSite);
            Check("a group folder is refused", Look(Path.Combine(www, "clients")).Problem == I18n.T("project.own.badGroup"), Look(Path.Combine(www, "clients")).Problem);
            Check("a folder inside a project", Look(Path.Combine(www, "shop", "sub")).Problem == I18n.T("project.own.badNested"));
            Check("a folder deeper in a group", Look(Path.Combine(www, "clients", "acme", "deep")).Problem == I18n.T("project.own.badNested"));
            Check("a dot folder in the projects folder", Look(Path.Combine(www, ".hidden")).Problem != null);
            if (OS.IsWindows)
                Check("another spelling of the path", Look(Path.Combine(www.ToUpperInvariant(), "SHOP")).InPlaceSite == "shop");
            Check("Portly's own folder", Look(Paths.Root).Problem == I18n.T("project.own.badPortly") && Look(Paths.Usr).Problem == I18n.T("project.own.badPortly")
                && Look(Paths.AppDir).Problem == I18n.T("project.own.badPortly"), Look(Paths.Usr).Problem);
            var junction = Path.Combine(temp, "to-www-" + Guid.NewGuid().ToString("N").Substring(0, 4));
            if (Link(junction, www))
                Check("a link to the projects folder is the projects folder", Look(junction).Problem == I18n.T("project.own.badRoot"), Look(junction).Problem);
            // a link whose target lies behind another link
            var door = Path.Combine(temp, "door-" + Guid.NewGuid().ToString("N").Substring(0, 4));
            var chained = door + "-2";
            if (Link(door, Path.GetDirectoryName(www)) && Link(chained, Path.Combine(door, Path.GetFileName(www))))
                Check("a link through another link too", Look(chained).Problem == I18n.T("project.own.badRoot"), Look(chained).Problem);
            var o = new ProjectImport.Options { Source = Look(NewDir(temp, "index.php")), Name = "shop" };
            NewServer();
            Check("validate: the name is taken", ProjectImport.Validate(o) == I18n.T("err.projectExists", "shop"));
            o.Name = "SHOP";
            Check("validate: taken without case", ProjectImport.Validate(o) == I18n.T("err.projectExists", "SHOP"));
            o.Name = "bad name";
            Check("validate: invalid name", ProjectImport.Validate(o) == I18n.T("err.projectName"));
            o.Name = "new"; o.Parent = "../x";
            Check("validate: invalid parent", ProjectImport.Validate(o) != null);
            o.Parent = null;
            Check("validate: ok", ProjectImport.Validate(o) == null, ProjectImport.Validate(o));
            Check("validate: nothing chosen", ProjectImport.Validate(null) != null && ProjectImport.Validate(new ProjectImport.Options()) != null);
            o.SqlFile = Path.Combine(temp, "missing.sql"); o.CreateDb = true; o.DbName = "new";
            Check("validate: missing dump", ProjectImport.Validate(o) == I18n.T("project.own.sqlMissing", o.SqlFile));
            var tar = Path.Combine(temp, "d.tar.gz"); Touch(tar);
            o.SqlFile = tar;
            Check("validate: tar.gz is not a dump", ProjectImport.Validate(o) != null);
            var sql = Path.Combine(temp, "d.sql"); Touch(sql);
            o.SqlFile = sql; o.CreateDb = false;
            Check("validate: a dump needs a database", ProjectImport.Validate(o) == I18n.T("project.own.sqlNeedsDb"));
            o.CreateDb = true; o.DbName = "a b";
            Check("validate: database name", ProjectImport.Validate(o) == I18n.T("project.own.dbInvalid"));
            o.DbName = "mysql";
            Check("validate: system database", ProjectImport.Validate(o) != null);
            o.DbName = "taken"; ((FakeServer)ProjectImport.Db).Dbs.Add("Taken");
            Check("validate: database exists", ProjectImport.Validate(o) == I18n.T("project.own.dbExists", "taken"));
            ((FakeServer)ProjectImport.Db).Up = false; o.DbName = "free";
            Check("validate: server stopped", ProjectImport.Validate(o) == I18n.T("err.mysqlNotRunning"));
        }

        /// <summary>A junction on Windows (no rights needed), a symlink elsewhere.</summary>
        static bool Link(string link, string target)
        {
            try
            {
                if (OS.IsWindows) ProcessUtil.Run("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"");
                else Directory.CreateSymbolicLink(link, target);
                return new DirectoryInfo(link).LinkTarget != null;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------ the import

        static ProjectImport.Result Go(ProjectImport.Options o, CancellationToken ct = default(CancellationToken), ProjectImport.ProgressHandler progress = null)
        {
            return ProjectImport.RunAsync(o, progress, ct).GetAwaiter().GetResult();
        }

        const string LiveWp = "<?php\ndefine('DB_NAME','live');\ndefine('DB_USER','u');\ndefine('DB_PASSWORD','top-secret');\ndefine('DB_HOST','localhost');\n";

        static void ImportRunFolder(string temp)
        {
            var www = NewProjects(temp);
            var server = NewServer();
            var src = NewDir(temp, "index.php", "css/site.css", ".git/config", "node_modules/x/y.js", "Thumbs.db", "shop.sql", ".htaccess");
            Directory.CreateDirectory(Path.Combine(src, "empty"));
            Put(src, "config.php", "<?php $dbname = 'shop'; $db_user='root';");
            Put(src, ".htaccess", "RewriteEngine On\nRewriteCond %{HTTP_HOST} !^www\\.live-shop\\.com$\nRewriteRule ^ https://www.live-shop.com%{REQUEST_URI} [R]\nphp_value upload_max_filesize 64M\n");
            var ro = Path.Combine(src, "css", "site.css");
            var time = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(ro, time);
            File.SetAttributes(ro, File.GetAttributes(ro) | FileAttributes.ReadOnly);
            var listedDuring = false;
            var seen = "";
            server.OnImport = (file, db, p, ct, opt) =>
            {
                seen = Listing(www);
                listedDuring = Sites.ScanAll().Count > 0;
                return new SqlImport.Result { Ok = true, Errors = 2, Message = "ERROR 1064 at line 3" };
            };
            var info = Look(src);
            var steps = new List<string>();
            var res = Go(new ProjectImport.Options { Source = info, Name = "shop", CreateDb = true, DbName = "shop", SqlFile = info.SqlCandidates[0], PatchConfig = true },
                progress: (s, d, t) => steps.Add(s));
            var dir = Path.Combine(www, "shop");
            Check("import: files copied", Has(dir, "index.php") && Has(dir, ".git/config") && Has(dir, "node_modules/x/y.js") && Has(dir, "shop.sql")
                && Directory.Exists(Path.Combine(dir, "empty")) && !Has(dir, "Thumbs.db") && res.Files == 7, res.Files + " " + Listing(dir));
            Check("import: times and read-only kept", File.GetLastWriteTimeUtc(Path.Combine(dir, "css", "site.css")) == time
                && (File.GetAttributes(Path.Combine(dir, "css", "site.css")) & FileAttributes.ReadOnly) != 0);
            Check("import: staging was hidden from the list", !listedDuring && seen.StartsWith(".portly-import-"), seen);
            Check("import: no staging left, final folder not hidden", Listing(www) == "shop" && (File.GetAttributes(dir) & FileAttributes.Hidden) == 0, Listing(www));
            Check("import: listed afterwards", Sites.ScanAll().Select(s => s.Name).SequenceEqual(new[] { "shop" }));
            Check("import: database and restricted user", server.Dbs.SequenceEqual(new[] { "shop" }) && server.Users.Count == 0 && server.Calls.Any(c => c.StartsWith("import shop as portly_imp_test single")), string.Join(";", server.Calls));
            Check("import: the account is dropped right after a good import", LastRun(server) == "dropuser portly_imp_test" && server.Calls.Count(c => c.StartsWith("dropuser")) == 1, string.Join(";", server.Calls));
            Check("import: source untouched", Has(src, "Thumbs.db") && !Listing(src).Contains(".portly"));
            Check("import: result", res.SiteName == "shop" && res.Url.Contains("shop.") && res.DbName == "shop" && res.PatchedFile == null && res.Sql.Errors == 2
                && res.Text.Contains("2 statements failed") && res.Text.Contains("127.0.0.1") && res.Text.Contains("config.php:1"), res.Text);
            Check("import: .htaccess notes", res.Notes.Contains(I18n.T("project.own.noteHost", 2, "live-shop.com")) && res.Notes.Contains(I18n.T("project.own.notePhpValue", 4))
                && res.Notes.Contains(I18n.T("project.own.noteUrl")), string.Join(" | ", res.Notes));
            Check("import: progress told", steps.Contains(I18n.T("project.own.counting")) && steps.Any(s => s.StartsWith("Copying files")) && steps.Any(s => s.StartsWith("Importing")) && steps.Last() == I18n.T("project.own.finishing"), string.Join(";", steps));
            File.SetAttributes(ro, FileAttributes.Normal);

            // wp-config rewritten, original outside the project; a sub-project
            src = NewDir(temp, "index.php");
            Put(src, "wp-config.php", LiveWp);
            var ini = new Ini(Paths.SitesFile);
            ini.Set("shop/blog", "disabled", "1");
            ini.Save();
            res = Go(new ProjectImport.Options { Source = Look(src), Name = "blog", Parent = "shop", CreateDb = true, DbName = "shop_blog", PatchConfig = true });
            dir = Path.Combine(www, "shop", "blog");
            Check("import sub-project", res.SiteName == "shop/blog" && Has(dir, "wp-config.php") && Sites.ScanAll().Any(s => s.Name == "shop/blog" && s.Valid) && Listing(www) == "shop",
                res.SiteName + " " + string.Join(",", Sites.ScanAll().Select(s => s.Name + ":" + s.Valid)));
            Check("import: wp-config patched", res.PatchedFile == "wp-config.php" && Get(dir, "wp-config.php").Contains("'shop_blog'") && !Get(dir, "wp-config.php").Contains("top-secret"));
            Check("import: backup outside the projects folder", res.BackupFile != null && PathRules.IsUnder(res.BackupFile, Path.Combine(Paths.Backup, "projects", "shop", "blog"))
                && !PathRules.IsUnder(res.BackupFile, www) && File.ReadAllText(res.BackupFile) == LiveWp, res.BackupFile);
            Check("import: no password in the text", !res.Text.Contains("top-secret") && res.Sql == null && res.Text.Contains(I18n.T("project.own.dbEmpty", "shop_blog")), res.Text);

            // odd web folder without a sites marker, and a folder that is no site at all
            res = Go(new ProjectImport.Options { Source = Look(NewDir(temp, "composer.json", "htdocs/index.php")), Name = "odd" });
            var site = Sites.ScanAll().FirstOrDefault(s => s.Name == "odd");
            Check("import: htdocs becomes the web root", site != null && site.DocRoot == Path.Combine(www, "odd", "htdocs"), site == null ? "not listed" : site.DocRoot);
            res = Go(new ProjectImport.Options { Source = Look(NewDir(temp, "notes.txt")), Name = "plain" });
            Check("import: a folder without index files is listed", Sites.ScanAll().Any(s => s.Name == "plain"));
            res = Go(new ProjectImport.Options { Source = Look(NewDir(temp, "index.php")), Name = "example.com" });
            Check("import: domain name", res.Url.EndsWith("//example.com") && Sites.ScanAll().Any(s => s.Name == "example.com" && s.Host == "example.com"), res.Url);
        }

        static void ImportRunZip(string temp)
        {
            var www = NewProjects(temp);
            var server = NewServer();
            var zip = Zip(temp, "site.zip", "backup/homedir/public_html/index.php", "backup/homedir/public_html/.env=DB_DATABASE=live\nDB_USERNAME=u\nAPP_URL=https://live.com\n",
                "backup/homedir/mail/secret", "backup/mysql/live.sql=SELECT 1;");
            var info = Look(zip);
            var res = Go(new ProjectImport.Options { Source = info, Name = "site", CreateDb = true, DbName = "live", SqlFile = "backup/mysql/live.sql", PatchConfig = true });
            var dir = Path.Combine(www, "site");
            Check("import zip: only the website folder", Has(dir, "index.php") && Listing(dir) == ".env,index.php" && res.Files == 2, Listing(dir));
            Check("import zip: the dump inside the zip", server.Calls.Contains("foreign SELECT 1;") && server.Calls.Contains("import live as portly_imp_test single: SELECT 1;"), string.Join(";", server.Calls));
            Check("import zip: .env and APP_URL", Get(dir, ".env").Contains("DB_USERNAME=root") && Get(dir, ".env").Contains("APP_URL=" + res.Url), Get(dir, ".env"));
            Check("import zip: temp files removed", !Directory.GetDirectories(Paths.Tmp, "own-import-*").Any() && Listing(www) == "site", Listing(www));

            // a dump that lies in the web folder is copied like every file
            info = Look(Zip(temp, "s2.zip", "index.php", "db.sql=x"));
            res = Go(new ProjectImport.Options { Source = info, Name = "s2", CreateDb = true, DbName = "s2", SqlFile = info.SqlCandidates[0] });
            Check("import zip: dump inside the site stays", Has(Path.Combine(www, "s2"), "db.sql"));
        }

        static void ImportCancel(string temp)
        {
            var www = NewProjects(temp);
            var server = NewServer();
            var src = NewDir(temp, "index.php");
            for (int i = 0; i < 40; i++) Put(src, "d" + i + "/f.txt", new string('z', 1000));
            Put(src, "wp-config.php", LiveWp);
            Put(src, "ro.txt", "x");
            File.SetAttributes(Path.Combine(src, "ro.txt"), FileAttributes.ReadOnly);
            var sql = Path.Combine(temp, "c.sql");
            Touch(sql, "SELECT 1;");
            var zip = Path.Combine(temp, "c.zip");
            ZipFile.CreateFromDirectory(src, zip);
            var iniBefore = File.ReadAllText(Paths.SitesFile);
            var backups = Path.Combine(Paths.Backup, "projects", "c");

            Func<bool> clean = () => Listing(www) == "" && server.Dbs.Count == 0 && server.Users.Count == 0 && File.ReadAllText(Paths.SitesFile) == iniBefore
                && !Directory.Exists(backups) && !Directory.GetDirectories(Paths.Tmp, "own-import-*").Any();
            Func<bool> cleanText = () => Listing(www) == "" && server.Dbs.Count == 0 && server.Users.Count == 0;

            foreach (var source in new[] { src, zip })
            {
                var kind = source == zip ? " (zip)" : " (folder)";
                var info = Look(source);
                Func<ProjectImport.Options> options = () => new ProjectImport.Options { Source = info, Name = "c", Parent = null, CreateDb = true, DbName = "c", SqlFile = sql, PatchConfig = true, WpReplaceUrl = true };
                ProjectImport.Wp = (d, a, log, ct) => Task.FromResult(new RunResult { ExitCode = 1, Output = "no" });
                foreach (var stage in new[] { "counting", "Copying", "Importing", "finishing" })
                {
                    server.OnImport = null;
                    var cts = new CancellationTokenSource();
                    var word = stage == "counting" ? I18n.T("project.own.counting") : stage == "finishing" ? I18n.T("project.own.finishing") : stage;
                    var error = Catch(() => Go(options(), cts.Token, (s, d, t) => { if (s.StartsWith(word)) cts.Cancel(); }));
                    Check("cancel while " + stage + kind, error != null && (error.StartsWith("OperationCanceled") || error.StartsWith("TaskCanceled")) && clean(), error + " [" + Listing(www) + "]");
                }
                var before = new CancellationTokenSource();
                before.Cancel();
                var e = Catch(() => Go(options(), before.Token));
                Check("cancel before the start" + kind, e != null && e.Contains("Canceled") && clean(), e);

                var inImport = new CancellationTokenSource();
                server.OnImport = (f, db, p, ct, o) => { inImport.Cancel(); return new SqlImport.Result { Cancelled = true }; };
                e = Catch(() => Go(options(), inImport.Token));
                Check("cancel inside the import" + kind, e != null && e.Contains("Canceled") && clean(), e);
                Check("cancel inside the import: the database goes before the account" + kind, LastRun(server) == "drop c;dropuser portly_imp_test", string.Join(";", server.Calls));

                var inWp = new CancellationTokenSource();
                server.OnImport = null;
                ProjectImport.Wp = (d, a, log, ct) => { inWp.Cancel(); throw new OperationCanceledException(ct); };
                e = Catch(() => Go(options(), inWp.Token));
                Check("cancel inside WP-CLI" + kind, e != null && e.Contains("Canceled") && clean(), e + " [" + Listing(www) + "]");
                ProjectImport.Wp = (d, a, log, ct) => Task.FromResult(new RunResult { ExitCode = 1, Output = "no" });

                server.OnImport = (f, db, p, ct, o) => new SqlImport.Result { Ok = true, OtherDatabases = "a, b" };
                e = Catch(() => Go(options()));
                Check("two databases in the dump" + kind, e != null && e.Contains(I18n.T("project.own.multiDb", "a, b")) && clean(), e);
                Check("two databases: the database goes before the account" + kind, LastRun(server) == "drop c;dropuser portly_imp_test", string.Join(";", server.Calls));
                server.OnImport = (f, db, p, ct, o) => new SqlImport.Result { Ok = false, Message = "client gone" };
                e = Catch(() => Go(options()));
                Check("import fails" + kind, e != null && e.Contains("client gone") && clean(), e);
                server.OnImport = (f, db, p, ct, o) => throw new IOException("boom");
                e = Catch(() => Go(options()));
                Check("import throws" + kind, e != null && e.Contains("boom") && clean(), e);
                Check("import throws: the database goes before the account" + kind, LastRun(server) == "drop c;dropuser portly_imp_test", string.Join(";", server.Calls));
                server.OnImport = null;
                ProjectImport.FreeSpace = f => long.MaxValue;
                e = Catch(() => Go(options(), progress: (s, d, t) => { if (s == I18n.T("project.own.finishing")) throw new IOException("late"); }));
                // the account was dropped (or locked) after the good import; once the database is gone it is dropped for certain
                Check("failure after a good import" + kind, e != null && e.Contains("late") && clean() && LastRun(server) == "dropuser portly_imp_test;drop c;dropuser portly_imp_test", string.Join(";", server.Calls));
                server.OnImport = null;
                server.CreateError = "no database for you";
                e = Catch(() => Go(options()));
                Check("database cannot be created" + kind, e != null && e.Contains("no database for you") && clean(), e);
                server.CreateError = null;
                server.UserError = "no user";
                e = Catch(() => Go(options()));
                Check("import user cannot be created" + kind, e != null && e.Contains("no user") && clean(), e);
                server.UserError = null;
                server.Foreign = "PostgreSQL";
                var copied = false;
                e = Catch(() => Go(options(), progress: (s, d, t) => copied |= s.StartsWith("Copying")));
                Check("a foreign dump is refused before copying" + kind, e != null && e.Contains("PostgreSQL") && !copied && clean(), e);
                server.Foreign = null;
                ProjectImport.FreeSpace = f => 10;
                e = Catch(() => Go(options()));
                Check("not enough disk space" + kind, e != null && e.Contains("disk space") && clean(), e);
                ProjectImport.FreeSpace = f => long.MaxValue;

                // someone creates the target while the import runs: never merged into it
                server.OnImport = (f, db, p, ct, o) => { Put(www, "c/theirs.txt", "mine"); return new SqlImport.Result { Ok = true }; };
                e = Catch(() => Go(options()));
                Check("the target appears meanwhile" + kind, e != null && Listing(www) == "c" && Listing(Path.Combine(www, "c")) == "theirs.txt" && server.Dbs.Count == 0, e + " [" + Listing(www) + "]");
                RemoveTree(Path.Combine(www, "c"));
                server.OnImport = null;

                if (OS.IsWindows)
                {
                    // a program holds a file of the finished folder: the rename cannot happen
                    FileStream held = null;
                    server.OnImport = (f, db, p, ct, o) =>
                    {
                        var staging = Directory.GetDirectories(www, ".portly-import-*").Single();
                        held = new FileStream(Path.Combine(staging, "index.php"), FileMode.Open, FileAccess.Read, FileShare.Read);
                        new Thread(() => { Thread.Sleep(6500); held.Dispose(); }).Start();
                        return new SqlImport.Result { Ok = true };
                    };
                    e = Catch(() => Go(options()));
                    Check("the final rename fails: nothing is left" + kind, e != null && clean(), e + " [" + Listing(www) + "]");
                    server.OnImport = (f, db, p, ct, o) =>
                    {
                        var staging = Directory.GetDirectories(www, ".portly-import-*").Single();
                        held = new FileStream(Path.Combine(staging, "index.php"), FileMode.Open, FileAccess.Read, FileShare.Read);
                        new Thread(() => { Thread.Sleep(1500); held.Dispose(); }).Start();
                        return new SqlImport.Result { Ok = true };
                    };
                    var ok = Catch(() => Go(options()));
                    Check("a short lock is waited out" + kind, ok == null && Listing(www) == "c", ok);
                    server.OnImport = null;
                    server.Dbs.Clear();
                    RemoveTree(Path.Combine(www, "c"));
                    File.WriteAllText(Paths.SitesFile, iniBefore);
                    RemoveTree(backups);
                }
            }
            File.SetAttributes(Path.Combine(src, "ro.txt"), FileAttributes.Normal);
        }

        static void ImportInPlace(string temp)
        {
            var www = NewProjects(temp);
            var server = NewServer();
            var dir = Path.Combine(www, "live");
            Put(dir, "index.php", "x");
            Put(dir, "wp-config.php", LiveWp);
            Put(dir, "wp-content/x.php", "x");
            var sql = Path.Combine(temp, "p.sql");
            Touch(sql, "SELECT 1;");
            var info = Look(dir);
            Func<ProjectImport.Options> options = () => new ProjectImport.Options { Source = info, Name = "ignored", CreateDb = true, DbName = "live", SqlFile = sql, PatchConfig = true, WpReplaceUrl = true };
            var cts = new CancellationTokenSource();
            ProjectImport.Wp = (d, a, log, ct) =>
            {
                if (a.StartsWith("config get DB_HOST")) return Task.FromResult(new RunResult { ExitCode = 0, Output = "127.0.0.1" + (Settings.Current.MysqlPort == 3306 ? "" : ":" + Settings.Current.MysqlPort) });
                if (a.StartsWith("config get DB_NAME")) return Task.FromResult(new RunResult { ExitCode = 0, Output = "live" });
                cts.Cancel();
                throw new OperationCanceledException(ct);
            };
            var e = Catch(() => Go(options(), cts.Token));
            Check("in place cancel: settings file and mu-plugin restored", e != null && e.Contains("Canceled") && Get(dir, "wp-config.php") == LiveWp
                && !Has(dir, "wp-content/mu-plugins/portly-local-ca.php") && server.Dbs.Count == 0 && Has(dir, "index.php"), e + " " + Get(dir, "wp-config.php"));
            var res = Go(new ProjectImport.Options { Source = info, CreateDb = true, DbName = "live", PatchConfig = true });
            Check("in place: nothing copied, config patched", res.SiteName == "live" && res.Files == 0 && res.PatchedFile == "wp-config.php" && Listing(www) == "live"
                && !res.Text.Contains(I18n.T("project.own.doneFiles", "0")) && Get(dir, "wp-config.php").Contains("'root'"), res.Text);
            res = Go(new ProjectImport.Options { Source = Look(dir), CreateDb = true, DbName = "other", PatchConfig = false });
            Check("in place: without the option the file is only pointed at", res.PatchedFile == null && res.Text.Contains("wp-config.php:2"), res.Text);
            Put(dir, "wp-config.php", "<?php define('DB_NAME','x1');define('DB_USER','root');define('DB_PASSWORD','');define('DB_HOST','127.0.0.1" + (Settings.Current.MysqlPort == 3306 ? "" : ":" + Settings.Current.MysqlPort) + "');");
            res = Go(new ProjectImport.Options { Source = Look(dir), CreateDb = true, DbName = "x1", PatchConfig = true });
            Check("a script that already fits is left alone", res.PatchedFile == null && res.Text.Contains(I18n.T("project.own.configOk")), res.Text);
        }

        static void ImportWordPress(string temp)
        {
            var www = NewProjects(temp);
            var server = NewServer();
            var sql = Path.Combine(temp, "w.sql");
            Touch(sql, "SELECT 1;");
            var host = "127.0.0.1" + (Settings.Current.MysqlPort == 3306 ? "" : ":" + Settings.Current.MysqlPort);
            var commands = new List<string>();
            var dbHost = host;
            var home = "https://www.live.com";
            var replaceFails = false;
            ProjectImport.Wp = (d, a, log, ct) =>
            {
                commands.Add(a);
                var output = a.StartsWith("config get DB_HOST") ? dbHost : a.StartsWith("config get DB_NAME") ? Path.GetFileName(d).StartsWith(".") ? "wp" + server.Dbs.Count : "?"
                    : a.StartsWith("option get home") ? "Deprecated: x\n" + home : "Success";
                if (a.StartsWith("config get DB_NAME")) output = server.Dbs.Last();
                return Task.FromResult(new RunResult { ExitCode = a.StartsWith("search-replace") && replaceFails ? 1 : 0, Output = output });
            };
            Func<string, ProjectImport.Result> go = name =>
            {
                commands.Clear();
                var src = NewDir(temp, "index.php", "wp-content/index.php");
                Put(src, "wp-config.php", LiveWp);
                return Go(new ProjectImport.Options { Source = Look(src), Name = name, CreateDb = true, DbName = name, SqlFile = sql, PatchConfig = true, WpReplaceUrl = true });
            };
            var res = go("wp1");
            Check("wordpress: address replaced in staging", commands.Any(c => c.StartsWith("search-replace " + Deploy.Arg("https://www.live.com") + " " + Deploy.Arg(res.Url) + " --all-tables")) && res.Notes.Contains(I18n.T("project.own.wpUrlDone", home, res.Url))
                && !res.Notes.Contains(I18n.T("project.own.noteUrl")) && Has(Path.Combine(www, "wp1"), "wp-content/mu-plugins/portly-local-ca.php"), string.Join(" | ", commands.Concat(res.Notes)));
            dbHost = "db.live-host.com";
            res = go("wp2");
            Check("wordpress: never search-replace a server elsewhere", !commands.Any(c => c.StartsWith("search-replace")) && res.Notes.Any(n => n.Contains("could not be changed")), string.Join("|", commands));
            dbHost = host;
            home = "https://x.com\" --exec=\"evil();";
            res = go("wp3");
            Check("wordpress: an odd stored address never reaches the command line", !commands.Any(c => c.StartsWith("search-replace")) && res.Notes.Any(n => n.Contains("could not be changed")));
            home = "https://old.com"; replaceFails = true;
            res = go("wp4");
            Check("wordpress: WP-CLI fails, the import still succeeds", res.Notes.Any(n => n.Contains("could not be changed")) && Has(Path.Combine(www, "wp4"), "index.php") && res.Notes.Contains(I18n.T("project.own.noteUrl")));
            commands.Clear();
            var plain = NewDir(temp, "index.php");
            Put(plain, "wp-config.php", LiveWp);
            res = Go(new ProjectImport.Options { Source = Look(plain), Name = "wp5", CreateDb = true, DbName = "wp5", SqlFile = sql, PatchConfig = false, WpReplaceUrl = true });
            Check("wordpress: without the new settings WP-CLI is not run", commands.Count == 0 && res.Notes.Any(n => n.Contains("could not be changed")), string.Join("|", commands));
        }

        static void ImportOddFiles(string temp)
        {
            var www = NewProjects(temp);
            NewServer();
            var outside = NewDir(temp, "secret.txt", "sub/more.txt");
            var src = NewDir(temp, "index.php", "a/b.txt");
            var linked = Link(Path.Combine(src, "linked"), outside);
            var loop = Link(Path.Combine(src, "a", "loop"), src);
            var fileLink = false;
            try { File.CreateSymbolicLink(Path.Combine(src, "file-link"), Path.Combine(outside, "secret.txt")); fileLink = true; }
            catch (Exception ex) { Console.WriteLine("  (no file symlinks here: " + ex.GetType().Name + ")"); }
            var deep = string.Join("/", Enumerable.Repeat("a-rather-long-folder-name-0123456789", 8)) + "/file.txt";
            Put(src, deep, "deep");
            var names = new[] { "ş ğ ü (1) %20 & ^ ! ' ; = [x].php", ".hidden", "-dash", "e\u0301.txt" };
            foreach (var n in names) Put(src, n, "x");
            Touch(Path.Combine(src, "zero.bin"), "");
            FileStream held = null;
            if (OS.IsWindows)
            {
                Put(src, "locked.txt", "x");
                held = new FileStream(Path.Combine(src, "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            else
            {
                Put(src, "locked.txt", "x");
                File.SetUnixFileMode(Path.Combine(src, "locked.txt"), UnixFileMode.None);
                Put(src, "run.sh", "x");
                File.SetUnixFileMode(Path.Combine(src, "run.sh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            try
            {
                var res = Go(new ProjectImport.Options { Source = Look(src), Name = "odd" });
                var dir = Path.Combine(www, "odd");
                Check("links are never followed", linked && loop && !Directory.Exists(Path.Combine(dir, "linked")) && !Directory.Exists(Path.Combine(dir, "a", "loop"))
                    && res.Skipped.Contains("linked") && res.Skipped.Contains("a/loop"), "link " + linked + " " + string.Join(",", res.Skipped));
                if (fileLink) Check("file links are left out", !Has(dir, "file-link") && res.Skipped.Contains("file-link"));
                Check("long paths", Has(dir, deep) && Get(dir, deep) == "deep", (dir.Length + deep.Length).ToString());
                Check("odd names and empty files", names.All(n => Has(dir, n)) && Has(dir, "zero.bin"));
                var root = OS.IsWindows || Environment.UserName != "root";
                if (root) Check("a locked file is left out and listed", !Has(dir, "locked.txt") && res.Skipped.Contains("locked.txt") && res.Text.Contains("locked.txt"), res.Text);
                if (!OS.IsWindows) Check("unix modes kept", (File.GetUnixFileMode(Path.Combine(dir, "run.sh")) & UnixFileMode.UserExecute) != 0);
                Check("the target of a link is untouched", Has(outside, "secret.txt") && Has(outside, "sub/more.txt"));

                // a zip with the same long path
                var zip = RawZip(temp, new Z("index.php"), new Z(deep, "deep"));
                res = Go(new ProjectImport.Options { Source = Look(zip), Name = "deepzip" });
                Check("long paths from a zip", Get(Path.Combine(www, "deepzip"), deep) == "deep");
            }
            finally { if (held != null) held.Dispose(); }
        }

        static void ImportManyFiles(string temp)
        {
            var www = NewProjects(temp);
            NewServer();
            var zip = Path.Combine(temp, "many.zip");
            using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
                for (int i = 0; i < 20000; i++)
                    using (var w = new StreamWriter(z.CreateEntry(i == 0 ? "index.php" : "d" + (i % 200) + "/f" + i + ".txt").Open())) w.Write("file " + i);
            var clock = Stopwatch.StartNew();
            var info = Look(zip);
            var inspect = clock.Elapsed;
            clock.Restart();
            var res = Go(new ProjectImport.Options { Source = info, Name = "many" });
            Check("20,000 files from a zip", res.Files == 20000 && info.Files == 20000, "inspect " + inspect.TotalSeconds.ToString("0.0") + " s, import " + clock.Elapsed.TotalSeconds.ToString("0.0") + " s");
            clock.Restart();
            info = Look(Path.Combine(www, "many"));
            Console.WriteLine("  inspect of the folder: " + clock.Elapsed.TotalSeconds.ToString("0.0") + " s");
            var copy = Path.Combine(temp, "many-copy");
            Directory.Move(Path.Combine(www, "many"), copy);
            clock.Restart();
            info = Look(copy);
            res = Go(new ProjectImport.Options { Source = info, Name = "many2" });
            Check("20,000 files from a folder", res.Files == 20000, clock.Elapsed.TotalSeconds.ToString("0.0") + " s");
        }

        static void ImportStale(string temp)
        {
            var www = NewProjects(temp);
            var server = NewServer();
            var old = Path.Combine(www, ".portly-import-0123abcd");
            var fresh = Path.Combine(www, ".portly-import-ffffffff");
            var theirs = Path.Combine(www, ".portly-import-notes");
            var outside = NewDir(temp, "keep.txt");
            foreach (var d in new[] { old, fresh, theirs }) Put(d, "x.txt", "x");
            File.SetAttributes(Path.Combine(old, "x.txt"), FileAttributes.ReadOnly);
            Link(Path.Combine(old, "link"), outside);
            var tmp = Path.Combine(Paths.Tmp, "own-import-deadbeef");
            Put(tmp, "dump.sql", "x");
            var then = DateTime.UtcNow.AddDays(-2);
            foreach (var d in new[] { old, theirs, tmp }) { Directory.SetCreationTimeUtc(d, then); Directory.SetLastWriteTimeUtc(d, then); }
            ProjectImport.CleanStale();
            if (OS.IsWindows)
                Check("stale: old staging and temp folders removed, others kept", !Directory.Exists(old) && !Directory.Exists(tmp) && Directory.Exists(fresh) && Directory.Exists(theirs), Listing(www));
            else
                Check("stale: young folders and other names kept", Directory.Exists(fresh) && Directory.Exists(theirs), Listing(www));
            Check("stale: a link inside is not followed", Has(outside, "keep.txt"));
            Check("stale: import users dropped when the server runs", server.StaleDropped == 1);
            server.Up = false;
            ProjectImport.CleanStale();
            Check("stale: not asked when stopped", server.StaleDropped == 1);
            Settings.Current.DocumentRoot = Path.Combine(temp, "gone");
            Check("stale: never throws", Catch(ProjectImport.CleanStale) == null);
        }

        static void ImportCreator(string temp)
        {
            var www = NewProjects(temp);
            var server = NewServer();
            Put(www, "Shop/index.php", "x");
            Check("creator: name taken without case", ProjectCreator.ValidateName("shop") == I18n.T("err.projectExists", "shop") && ProjectCreator.ValidateName("shop2") == null);
            Touch(Path.Combine(www, "afile"));
            Check("creator: a file of that name", ProjectCreator.ValidateName("afile") != null);

            server.Dbs.Add("blank1");
            var msg = ProjectCreator.CreateAsync("blank1", "blank", true, s => { }, CancellationToken.None).GetAwaiter().GetResult();
            Check("creator: an existing database is not reported as created", msg.Contains(I18n.T("project.dbKept", "blank1")) && !msg.Contains(I18n.T("project.dbCreated", "blank1")) && server.Calls.Count == 0, msg);
            msg = ProjectCreator.CreateAsync("blank2", "blank", true, s => { }, CancellationToken.None).GetAwaiter().GetResult();
            Check("creator: new database", msg.Contains(I18n.T("project.dbCreated", "blank2")) && server.Dbs.Contains("blank2"), msg);

            // WordPress from a prepared "download"
            var download = Path.Combine(Paths.Downloads, "wordpress-" + I18n.Code + ".zip");
            var keep = File.Exists(download) ? File.ReadAllBytes(download) : null;
            try
            {
                Directory.CreateDirectory(Paths.Downloads);
                File.Delete(download);
                using (var z = ZipFile.Open(download, ZipArchiveMode.Create))
                {
                    using (var w = new StreamWriter(z.CreateEntry("wordpress/wp-config-sample.php").Open())) w.Write("<?php\ndefine( 'DB_NAME', 'database_name_here' );\n");
                    using (var w = new StreamWriter(z.CreateEntry("wordpress/index.php").Open())) w.Write("x");
                }
                server.Dbs.Add("wpsite"); server.Dbs.Add("wpsite_2");
                msg = ProjectCreator.CreateAsync("wpsite", "wordpress", true, s => { }, CancellationToken.None).GetAwaiter().GetResult();
                Check("creator: WordPress gets a database of its own", msg.Contains(I18n.T("project.dbOtherName", "wpsite", "wpsite_3")) && Get(www, "wpsite/wp-config.php").Contains("'wpsite_3'"), msg);

                var cts = new CancellationTokenSource();
                var error = Catch(() => ProjectCreator.CreateAsync("sub", "wordpress", false, false, "Shop", s => { if (s == I18n.T("project.extracting")) cts.Cancel(); }, cts.Token).GetAwaiter().GetResult());
                var left = Directory.Exists(Path.Combine(Paths.Tmp, "extract")) ? Directory.GetDirectories(Path.Combine(Paths.Tmp, "extract"), "wp-*").Length : 0;
                Check("creator: cancel stops the extraction and leaves nothing", error != null && error.Contains("Canceled") && left == 0 && !Directory.Exists(Path.Combine(www, "Shop", "sub"))
                    && !File.ReadAllText(Paths.SitesFile).Contains("Shop/sub"), error + " " + left);
                ProjectCreator.CreateAsync("sub", "blank", false, false, "Shop", s => { }, CancellationToken.None).GetAwaiter().GetResult();
                Check("creator: sub-project marked after it exists", new Ini(Paths.SitesFile).GetBool("Shop/sub", "sub", false));

                File.WriteAllText(download, "broken");
                File.SetLastWriteTime(download, DateTime.Now);
                error = Catch(() => ProjectCreator.CreateAsync("wpbroken", "wordpress", false, s => { }, CancellationToken.None).GetAwaiter().GetResult());
                Check("creator: a broken download is removed", error != null && !File.Exists(download) && !Directory.Exists(Path.Combine(www, "wpbroken")), error);
            }
            finally
            {
                try { File.Delete(download); } catch { }
                if (keep != null) File.WriteAllBytes(download, keep);
            }
        }

        static void ImportWpRunner(string temp)
        {
            if (PackageTypes.ActiveDir("php") == null || PackageTypes.ActiveDir("wpcli") == null) { Console.WriteLine("  SKIP PHP / WP-CLI not installed"); return; }
            var dir = NewDir(temp);
            var r = Deploy.WpAsync(dir, "cli version", s => { }, CancellationToken.None).GetAwaiter().GetResult();
            Check("wp runner: a command", r.Ok && r.Output.Split('\n').Last().StartsWith("WP-CLI"), r.Output);
            r = Deploy.WpAsync(dir, "option get home", s => { }, CancellationToken.None).GetAwaiter().GetResult();
            Check("wp runner: a failing command", !r.Ok && r.Output != "", r.Output);
            Put(dir, "slow.php", "<?php sleep(60);");
            var cts = new CancellationTokenSource(1500);
            var clock = Stopwatch.StartNew();
            var error = Catch(() => Deploy.WpAsync(dir, "eval-file \"" + Path.Combine(dir, "slow.php") + "\" --skip-wordpress", s => { }, cts.Token).GetAwaiter().GetResult());
            Check("wp runner: cancel ends the process", error != null && error.Contains("Canceled") && clock.Elapsed.TotalSeconds < 20, error + " after " + clock.Elapsed.TotalSeconds.ToString("0.0") + " s");
        }
    }
}
