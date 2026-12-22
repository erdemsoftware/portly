using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Portly.Config;
using Portly.Core;
using Portly.Packages;
using Portly.Services;

namespace Portly.Tools
{
    public class ImportSource
    {
        public string Kind;          // laragon | xampp
        public string Root;
        public string ProjectsDir;
        public int ProjectCount;
        public string MysqlBin;      // folder with mysqld.exe, mysql.exe, mysqldump.exe (null = no database)
        public string MysqlIni;      // their my.ini (may be null)
        public string MysqlData;
        public int MysqlPort = 3306;
        public string MysqlVersion = "";
        public string Product = "";   // display name: Laragon, XAMPP, WampServer ...
        public string Name { get { return (Product != "" ? Product : Kind) + " (" + Root + ")"; } }
        public override string ToString() { return Name; }
    }

    /// <summary>
    /// Move from Laragon, XAMPP, WampServer, AMPPS, UwAmp, Uniform Server, Open Server, EasyPHP, MAMP
    /// (and projects from Laravel Herd / Local): projects (use the folder in place, or copy it) and databases
    /// (dumped with the old installation's own mysqldump and loaded into Portly's MySQL).
    /// </summary>
    public static class Importer
    {
        static readonly string[] SystemDbs = { "information_schema", "mysql", "performance_schema", "sys", "phpmyadmin" };

        /// <summary>Known stacks: product name, folder names to look for on every drive, project folders inside.</summary>
        static readonly string[][] Stacks =
        {
            // product, folder patterns (on each drive / Program Files), project folders
            new[] { "WampServer", "wamp64|wamp", "www" },
            new[] { "AMPPS", @"Ampps|Program Files\Ampps|Program Files (x86)\Ampps", "www" },
            new[] { "UwAmp", "UwAmp", "www" },
            new[] { "Uniform Server", "UniServerZ|UniServer", "www" },
            new[] { "Open Server", "OSPanel|OpenServer", "home|domains" },
            new[] { "EasyPHP", "EasyPHP*", "eds-www|www" },
            new[] { "MAMP", "MAMP", "htdocs" },
        };

        public static List<ImportSource> Detect()
        {
            var list = new List<ImportSource>();
            // the AMP stacks below are Windows programs; on macOS / Linux only the folders that exist there are offered
            if (OS.IsWindows)
            {
                var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName).ToList();
                foreach (var drive in drives)
                {
                    var lr = Path.Combine(drive, "laragon");
                    if (File.Exists(Path.Combine(lr, "laragon.exe"))) { var s = Laragon(lr); if (s != null) list.Add(s); }
                    var xr = Path.Combine(drive, "xampp");
                    if (Directory.Exists(Path.Combine(xr, "htdocs"))) { var s = Xampp(xr); if (s != null) list.Add(s); }
                    foreach (var st in Stacks)
                        foreach (var pattern in st[1].Split('|'))
                            foreach (var root in Match(drive, pattern))
                            {
                                if (list.Any(x => PathRules.Same(x.Root, root))) continue;
                                var s = Generic(st[0], root, st[2].Split('|'));
                                if (s != null) list.Add(s);
                            }
                }
            }
            // projects only: these keep their databases inside their own app (or, for XAMPP / MAMP on Unix, run as another user)
            foreach (var pair in ProjectOnlySources())
                if (Directory.Exists(pair[1]) && Count(pair[1]) > 0 && !list.Any(x => PathRules.Same(x.ProjectsDir, pair[1])))
                    list.Add(new ImportSource { Kind = "projects", Product = pair[0], Root = pair[1], ProjectsDir = pair[1], ProjectCount = Count(pair[1]) });
            return list;
        }

        /// <summary>Product name and projects folder of every source that only offers projects on this system.</summary>
        public static List<string[]> ProjectOnlySources()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var list = new List<string[]>
            {
                new[] { "Laravel Herd", Path.Combine(home, "Herd") },
                new[] { "Local (Flywheel)", Path.Combine(home, "Local Sites") },
            };
            if (OS.IsMac)
            {
                list.Add(new[] { "MAMP", "/Applications/MAMP/htdocs" });
                list.Add(new[] { "Laravel Valet / Apache", Path.Combine(home, "Sites") });
            }
            else if (OS.IsLinux)
            {
                list.Add(new[] { "XAMPP", "/opt/lampp/htdocs" });
            }
            return list;
        }

        static IEnumerable<string> Match(string drive, string pattern)
        {
            if (!pattern.Contains("*")) { var d = Path.Combine(drive, pattern); if (Directory.Exists(d)) yield return d; yield break; }
            string[] found;
            try { found = Directory.GetDirectories(drive, pattern, SearchOption.TopDirectoryOnly); } catch { yield break; }
            foreach (var d in found) yield return d;
        }

        /// <summary>Any other AMP stack: find the projects folder and the newest mysqld.exe below the root.</summary>
        static ImportSource Generic(string product, string root, string[] projectDirs)
        {
            var projects = projectDirs.Select(d => Path.Combine(root, d)).FirstOrDefault(Directory.Exists);
            if (projects == null) return null;
            var src = new ImportSource { Kind = "generic", Product = product, Root = root, ProjectsDir = projects, ProjectCount = Count(projects) };
            var mysqld = FindFiles(root, OS.Exe("mysqld"), 6).OrderByDescending(f => PackageTypes.ParseVersion(f)).FirstOrDefault();
            if (mysqld != null)
            {
                src.MysqlBin = Path.GetDirectoryName(mysqld);
                var home = Path.GetDirectoryName(src.MysqlBin);
                src.MysqlIni = new[] { Path.Combine(src.MysqlBin, "my.ini"), Path.Combine(home, "my.ini"), Path.Combine(root, "my.ini") }.FirstOrDefault(File.Exists);
                ReadMyIni(src);
                if (src.MysqlData == null || !Directory.Exists(src.MysqlData))
                    src.MysqlData = new[] { Path.Combine(home, "data"), Path.Combine(root, @"mysql\data"), Path.Combine(root, "data") }
                        .FirstOrDefault(d => Directory.Exists(Path.Combine(d, "mysql")));
                if (src.MysqlData == null) src.MysqlBin = null;
                else
                {
                    var r = ProcessUtil.Run(mysqld, "--version", src.MysqlBin, null, 15000);
                    var m = Regex.Match(r.Output, @"Ver\s+([\d.]+)(-MariaDB)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    src.MysqlVersion = m.Success ? m.Groups[1].Value + (m.Groups[2].Success ? " MariaDB" : "") : PackageTypes.Label(home);
                }
            }
            return src;
        }

        static IEnumerable<string> FindFiles(string dir, string name, int depth)
        {
            var result = new List<string>();
            try
            {
                var f = Path.Combine(dir, name);
                if (File.Exists(f)) result.Add(f);
                if (depth <= 0) return result;
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    var n = Path.GetFileName(sub).ToLowerInvariant();
                    if (n == "www" || n == "htdocs" || n == "home" || n == "domains" || n == "node_modules" || n == "data" || n == "tmp" || n == "logs") continue;
                    result.AddRange(FindFiles(sub, name, depth - 1));
                }
            }
            catch { }
            return result;
        }

        static ImportSource Laragon(string root)
        {
            var src = new ImportSource { Kind = "laragon", Product = "Laragon", Root = root };
            var ini = new Ini(Path.Combine(root, @"usr\laragon.ini"));
            var docRoot = ini.Get("apache", "DocumentRoot", "");
            if (docRoot == "") docRoot = ini.Get("nginx", "DocumentRoot", "");
            src.ProjectsDir = Directory.Exists(docRoot) ? docRoot : Path.Combine(root, "www");
            // active MySQL version: usr\profile\default.ini (new Laragon) or laragon.ini (old)
            var ver = new Ini(Path.Combine(root, @"usr\profile\default.ini")).Get("mysql", "Version", "");
            if (ver == "") ver = ini.Get("mysql", "Version", "");
            var mysqlRoot = Path.Combine(root, @"bin\mysql");
            string dir = ver != "" && Directory.Exists(Path.Combine(mysqlRoot, ver)) ? Path.Combine(mysqlRoot, ver)
                : Directory.Exists(mysqlRoot) ? Directory.GetDirectories(mysqlRoot).Where(d => File.Exists(Path.Combine(d, @"bin\mysqld.exe"))).OrderByDescending(d => PackageTypes.ParseVersion(d)).FirstOrDefault() : null;
            if (dir != null)
            {
                src.MysqlBin = Path.Combine(dir, "bin");
                src.MysqlIni = File.Exists(Path.Combine(dir, "my.ini")) ? Path.Combine(dir, "my.ini") : null;
                src.MysqlVersion = PackageTypes.Label(Path.GetFileName(dir));
                ReadMyIni(src);
                if (src.MysqlData == null)
                {
                    var dataRoot = ini.Get("preferences", "DataDir", Path.Combine(root, "data"));
                    var v = PackageTypes.ParseVersion(dir);
                    var guess = Path.Combine(dataRoot, "mysql-" + v.Major + "." + v.Minor);
                    src.MysqlData = Directory.Exists(guess) ? guess : Path.Combine(dataRoot, "mysql-" + v.Major);
                }
            }
            src.ProjectCount = Count(src.ProjectsDir);
            return src;
        }

        static ImportSource Xampp(string root)
        {
            var src = new ImportSource { Kind = "xampp", Product = "XAMPP", Root = root, ProjectsDir = Path.Combine(root, "htdocs") };
            var bin = Path.Combine(root, @"mysql\bin");
            if (File.Exists(Path.Combine(bin, OS.Exe("mysqld"))))
            {
                src.MysqlBin = bin;
                src.MysqlIni = File.Exists(Path.Combine(bin, "my.ini")) ? Path.Combine(bin, "my.ini") : null;
                src.MysqlData = Path.Combine(root, @"mysql\data");
                ReadMyIni(src);
                var r = ProcessUtil.Run(Path.Combine(bin, OS.Exe("mysqld")), "--version", bin, null, 15000);
                var m = Regex.Match(r.Output, @"Ver\s+([\d.]+)(-MariaDB)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (m.Success) src.MysqlVersion = m.Groups[1].Value + (m.Groups[2].Success ? " MariaDB" : "");
            }
            src.ProjectCount = Count(src.ProjectsDir);
            return src;
        }

        static void ReadMyIni(ImportSource src)
        {
            if (src.MysqlIni == null) return;
            var ini = new Ini(src.MysqlIni);
            var data = ini.Get("mysqld", "datadir", "").Trim('"');
            if (data != "") src.MysqlData = Path.GetFullPath(Path.IsPathRooted(data) ? data : Path.Combine(Path.GetDirectoryName(src.MysqlIni), data));
            int port;
            if (int.TryParse(ini.Get("mysqld", "port", ""), out port)) src.MysqlPort = port;
        }

        static int Count(string dir)
        {
            try { return Directory.Exists(dir) ? Directory.GetDirectories(dir).Length : 0; } catch { return 0; }
        }

        // =====================================================================
        // Projects
        // =====================================================================
        /// <summary>Use the old projects folder as Portly's projects folder (nothing is copied).</summary>
        public static void UseProjectsInPlace(ImportSource src)
        {
            Settings.Current.DocumentRoot = src.ProjectsDir;
            Settings.Current.Save();
            Log.Info(I18n.T("import.projectsLinked", src.ProjectsDir));
        }

        /// <summary>Copy every project folder into Portly's projects folder (existing folders are skipped).</summary>
        public static int CopyProjects(ImportSource src, Action<string> status, CancellationToken ct)
        {
            var target = Settings.Current.DocumentRoot;
            if (PathRules.Same(target, src.ProjectsDir)) return 0;
            int copied = 0;
            foreach (var dir in Directory.GetDirectories(src.ProjectsDir))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                var dest = Path.Combine(target, name);
                if (Directory.Exists(dest)) { Log.Warn(I18n.T("import.skipExists", name)); continue; }
                status(I18n.T("import.copying", name));
                // robocopy is on every Windows since Vista and keeps attributes and long paths; cp -a elsewhere
                try { Database.CopyDirectory(dir, dest); copied++; }
                catch (Exception ex) { Log.Warn("copy " + name + ": " + ex.Message); }
            }
            Log.Info(I18n.T("import.projectsCopied", copied, target));
            return copied;
        }

        // =====================================================================
        // Databases
        // =====================================================================
        class Source : IDisposable
        {
            public int Port;
            public Process Temp;
            public string Cnf;
            public void Dispose()
            {
                try { if (Cnf != null) File.Delete(Cnf); } catch { }
                if (Temp != null)
                {
                    try { if (!Temp.HasExited) { ProcessUtil.KillTree(Temp.Id); Temp.WaitForExit(10000); } } catch { }
                }
            }
        }

        static string WriteCnf(string password, int port)
        {
            var f = Path.Combine(Paths.Tmp, "import-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".cnf");
            var pass = (password ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
            Database.WriteSecretFile(f, "[client]" + Database.Nl + "user=root" + Database.Nl + "password=\"" + pass + "\"" + Database.Nl + "host=127.0.0.1" + Database.Nl + "port=" + port + Database.Nl);
            return f;
        }

        /// <summary>Connect to the old server, or start it temporarily on a free port when it is not running.</summary>
        static async Task<Source> OpenSource(ImportSource src, string password, Action<string> status)
        {
            var s = new Source();
            var owner = ProcessUtil.IsPortInUse(src.MysqlPort) ? ProcessUtil.PortOwnerInfo(src.MysqlPort) : null;
            if (owner != null && PathRules.IsUnder(owner.Path, src.Root))
            {
                s.Port = src.MysqlPort;
            }
            else
            {
                status(I18n.T("import.startingSource", src.MysqlVersion));
                s.Port = ProcessUtil.FreePort(Enumerable.Range(3390, 40), new HashSet<int>());
                var args = (src.MysqlIni != null ? "--defaults-file=\"" + src.MysqlIni + "\"" : "--no-defaults") +
                           " --datadir=\"" + src.MysqlData + "\" --port=" + s.Port + " --bind-address=127.0.0.1 --console";
                var psi = new ProcessStartInfo(Path.Combine(src.MysqlBin, OS.Exe("mysqld")), args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                    WorkingDirectory = src.MysqlBin,
                };
                s.Temp = Process.Start(psi);
                JobObject.Add(s.Temp);
                s.Temp.BeginErrorReadLine();
                s.Temp.BeginOutputReadLine();
                var until = DateTime.Now.AddSeconds(60);
                while (DateTime.Now < until && !s.Temp.HasExited && !ProcessUtil.IsPortInUse(s.Port)) await Task.Delay(300);
                if (!ProcessUtil.IsPortInUse(s.Port)) { s.Dispose(); throw new Exception(I18n.T("import.sourceFailed")); }
            }
            s.Cnf = WriteCnf(password, s.Port);
            return s;
        }

        public class DbInfo { public string Name; public long Bytes; public override string ToString() { return Name; } }

        /// <summary>User databases of the old server with their size. Throws "access denied" when the password is wrong.</summary>
        public static async Task<List<DbInfo>> ListDatabasesAsync(ImportSource src, string password, Action<string> status)
        {
            using (var s = await OpenSource(src, password, status))
            {
                var sql = "SELECT s.schema_name, COALESCE(SUM(t.data_length + t.index_length), 0) FROM information_schema.schemata s " +
                          "LEFT JOIN information_schema.tables t ON t.table_schema = s.schema_name GROUP BY s.schema_name;";
                var r = ProcessUtil.Run(Path.Combine(src.MysqlBin, OS.Exe("mysql")), "--defaults-extra-file=\"" + s.Cnf + "\" --batch --skip-column-names", src.MysqlBin, null, 60000, sql);
                if (!r.Ok) throw new Exception(Clean(r.Output));
                var list = new List<DbInfo>();
                foreach (var line in r.Output.Split('\n'))
                {
                    var parts = line.Trim().Split('\t');
                    if (parts.Length < 2 || SystemDbs.Contains(parts[0], StringComparer.OrdinalIgnoreCase)) continue;
                    long b; long.TryParse(parts[1], out b);
                    list.Add(new DbInfo { Name = parts[0], Bytes = b });
                }
                return list.OrderBy(d => d.Name).ToList();
            }
        }

        /// <summary>Dump the chosen databases from the old server and load them into Portly's MySQL.</summary>
        public static async Task<string> ImportDatabasesAsync(ImportSource src, string password, List<string> names, Action<string> status, CancellationToken ct)
        {
            if (names.Count == 0) return "";
            var dumpDir = Path.Combine(Paths.Tmp, "import");
            Directory.CreateDirectory(dumpDir);
            var dump = Path.Combine(dumpDir, "dump-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".sql");
            using (var s = await OpenSource(src, password, status))
            {
                status(I18n.T("import.dumping", names.Count));
                var args = "--defaults-extra-file=\"" + s.Cnf + "\" --databases " + string.Join(" ", names.Select(n => "\"" + n + "\"")) +
                           " --routines --events --triggers --single-transaction --default-character-set=utf8mb4 --result-file=\"" + dump + "\"";
                var r = await Task.Run(() => ProcessUtil.Run(Path.Combine(src.MysqlBin, OS.Exe("mysqldump")), args, src.MysqlBin, null, 6 * 3600 * 1000), ct);
                if (!r.Ok || !File.Exists(dump)) throw new Exception(Clean(r.Output));
            }

            if (ServiceManager.MySql.State != ServiceState.Running)
            {
                status(I18n.T("import.startingPortly"));
                await ServiceManager.MySql.StartAsync();
                if (ServiceManager.MySql.State != ServiceState.Running) throw new Exception(I18n.T("err.mysqlNotRunning"));
            }
            status(I18n.T("import.loading"));
            var errors = await Task.Run(() => Load(dump), ct);
            try { File.Delete(dump); } catch { }
            Log.Info(I18n.T("import.dbDone", names.Count, errors));
            return I18n.T("import.dbDone", names.Count, errors);
        }

        /// <summary>Stream the dump into mysql.exe, fixing MariaDB-only syntax on the way. Returns the error count.</summary>
        static int Load(string dump)
        {
            var bin = MySqlService.BinDir;
            var cnf = WriteCnf(Settings.Current.MysqlRootPassword, Settings.Current.MysqlPort);
            int errors = 0;
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(bin, Database.ClientExe("mysql")), "--defaults-extra-file=\"" + cnf + "\" --default-character-set=utf8mb4 --force")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
                    WorkingDirectory = bin,
                };
                using (var p = Process.Start(psi))
                {
                    p.ErrorDataReceived += (o, e) => { if (!string.IsNullOrEmpty(e.Data) && e.Data.StartsWith("ERROR")) { errors++; Log.Warn("import: " + e.Data); } };
                    p.OutputDataReceived += (o, e) => { };
                    p.BeginErrorReadLine();
                    p.BeginOutputReadLine();
                    var filter = DumpFilter.ForActive();
                    using (var reader = new StreamReader(dump, new UTF8Encoding(false)))
                    using (var writer = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false), 1 << 16))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            writer.Write(filter.Apply(line));
                            writer.Write('\n');
                        }
                    }
                    p.WaitForExit();
                }
            }
            finally { try { File.Delete(cnf); } catch { } }
            return errors;
        }

        static string Clean(string output)
        {
            return string.Join("\n", (output ?? "").Split('\n').Select(l => l.Trim()).Where(l => l != "" && !l.Contains("[Warning]") && !l.Contains("Using a password")));
        }
    }


    /// <summary>
    /// Compatibility fixes for a dump that is streamed line by line. One instance per file: the filter remembers whether it is
    /// inside a string, a comment or a statement, so it only ever changes SQL code, never the data. No line is added or
    /// removed (the client's error line numbers stay those of the file). Works on text decoded either as UTF-8 or byte for
    /// byte as Latin-1: everything it looks for is plain ASCII.
    /// </summary>
    public class DumpFilter
    {
        readonly bool _toMaria;
        readonly Version _ver;
        readonly bool _single;

        // state carried from line to line
        char _quote;                 // ' " ` while inside a literal / identifier, else 0
        bool _comment;               // inside /* */ (not /*! */, whose content is SQL)
        bool _exec;                  // inside /*! */ or /*M! */
        string _delim = ";";
        char[] _stops;               // characters that matter inside a data statement
        bool _start = true;          // the next word starts a statement
        string _head = "";           // first word of the running statement, upper case
        string _prev = "";           // the word before, upper case
        bool _data;                  // inside the values of INSERT / REPLACE
        bool _named;                 // CREATE / ALTER: past the object type, where no DEFINER clause can follow
        bool _drop;                  // the running statement is being removed
        readonly List<string> _databases = new List<string>();

        static readonly char[] SingleQuoted = { '\'', '\\' }, DoubleQuoted = { '"', '\\' };
        static readonly Regex BareUse = new Regex(@"^\s*[Uu][Ss][Ee]\s+(?:`[^`]+`|[\w$\-]+)\s*$");
        static readonly Regex MySql8Comment = new Regex(@"\G/\*!80\d{3}\s[^*]*\*/");
        const string Account = @"(?:`(?:``|[^`])*`|'(?:''|\\.|[^'\\])*'|""(?:""""|\\.|[^""\\])*""|[\w$%.\-]+)";
        static readonly Regex Definer = new Regex(@"\GDEFINER\s*=\s*(?:CURRENT_USER(?:\s*\(\s*\))?|(?<user>" + Account + @")(?:\s*@\s*" + Account + ")?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ServerOnly = new Regex(@"\GSET\s+(?:@@(?:GLOBAL|SESSION)\s*\.\s*|@@|GLOBAL\s+|SESSION\s+)?(?:GTID_PURGED|GTID_NEXT|SQL_LOG_BIN)\b\s*:?=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex Collation = new Regex(@"^(?:(?<cs>utf8mb4)_(?:[a-z]+_){0,2}0900|(?:(?<cs>utf8mb4|utf8mb3|utf8|ucs2|utf16|utf32)_)?uca1400)_[a-z0-9_]*(?:ci|cs|ks|bin)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public DumpFilter(bool targetMariaDb, Version targetVersion) : this(targetMariaDb, targetVersion, false) { }

        /// <summary>
        /// singleDatabase: everything goes into the database the client is connected to. USE / CREATE / DROP / ALTER DATABASE
        /// and DEFINER clauses are removed, "olddb." in front of names too, and a second database stops the import (Abort).
        /// </summary>
        public DumpFilter(bool targetMariaDb, Version targetVersion, bool singleDatabase)
        {
            _toMaria = targetMariaDb;
            _ver = targetVersion;
            _single = singleDatabase;
            SetDelimiter(";");
        }

        public static DumpFilter ForActive() { return ForActive(false); }

        public static DumpFilter ForActive(bool singleDatabase)
        {
            var engine = Settings.Current.DbEngine;
            return new DumpFilter(engine == "mariadb", PackageTypes.ParseVersion(PackageTypes.ActiveFolder(engine)), singleDatabase);
        }

        /// <summary>singleDatabase: the file holds a second database; nothing after this may be imported.</summary>
        public bool Abort { get; private set; }

        /// <summary>The database names the file selects or creates (singleDatabase only).</summary>
        public IList<string> Databases { get { return _databases; } }

        /// <summary>The next line starts inside a string, identifier or comment.</summary>
        internal bool InText { get { return _quote != 0 || _comment; } }

        void SetDelimiter(string d)
        {
            _delim = d;
            _stops = new[] { '\'', '"', '`', '#', '-', '/', '*', '\\', d[0] };
        }

        public string Apply(string line)
        {
            if (Abort) return "";
            // MariaDB "sandbox mode" header, unknown to MySQL and old clients
            if (_quote == 0 && !_comment && line.StartsWith("/*M!999999", StringComparison.Ordinal)) return "";
            StringBuilder cut = null;   // the changed line; null while nothing was changed
            int copied = 0;             // up to here the line is in cut
            int drop = _drop ? 0 : -1;  // where the removed statement starts on this line
            int execAt = -1;            // where the current /*! starts on this line
            bool dropAtEol = false;
            int i = 0, n = line.Length;
            Action<int, int, string> replace = (from, to, with) =>
            {
                if (cut == null) cut = new StringBuilder(n);
                cut.Append(line, copied, from - copied).Append(with);
                copied = to;
            };

            while (i < n)
            {
                if (_quote != 0)
                {
                    int q = _quote == '`' ? line.IndexOf('`', i) : line.IndexOfAny(_quote == '\'' ? SingleQuoted : DoubleQuoted, i);
                    if (q < 0) break;
                    if (line[q] == '\\') { i = q + 2; continue; }
                    _quote = (char)0;   // a doubled quote simply opens the next one
                    i = q + 1;
                    continue;
                }
                if (_comment)
                {
                    int e = line.IndexOf("*/", i, StringComparison.Ordinal);
                    if (e < 0) break;
                    _comment = false;
                    i = e + 2;
                    continue;
                }
                if (_data)
                {
                    i = line.IndexOfAny(_stops, i);
                    if (i < 0) break;
                }
                char c = line[i];
                if (c == _delim[0] && string.CompareOrdinal(line, i, _delim, 0, _delim.Length) == 0)
                {
                    i += _delim.Length;
                    if (drop >= 0) { replace(drop, i, ""); drop = -1; }
                    EndStatement();
                    dropAtEol = false;
                    continue;
                }
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '#' || (c == '-' && i + 1 < n && line[i + 1] == '-' && (i + 2 >= n || line[i + 2] <= ' '))) break;
                if (c == '/' && i + 1 < n && line[i + 1] == '*')
                {
                    int m = i + 2 < n && line[i + 2] == '!' ? i + 3 : i + 3 < n && line[i + 2] == 'M' && line[i + 3] == '!' ? i + 4 : -1;
                    if (m < 0) { _comment = true; i += 2; continue; }
                    // MariaDB runs /*!80016 ... */ comments (its version number is higher) and fails on DEFAULT ENCRYPTION etc.
                    if (_toMaria && !_data && drop < 0)
                    {
                        var old = MySql8Comment.Match(line, i);
                        if (old.Success) { replace(i, i + old.Length, ""); i += old.Length; continue; }
                    }
                    execAt = i;
                    _exec = true;
                    while (m < n && char.IsDigit(line[m])) m++;
                    i = m;
                    continue;
                }
                if (_exec && c == '*' && i + 1 < n && line[i + 1] == '/') { _exec = false; i += 2; continue; }
                if (c == '\\')
                {
                    // a client command: only "\d" matters here (a new delimiter)
                    if (i + 1 < n && line[i + 1] == 'd') { var d = line.Substring(i + 2).Trim(); if (d != "") SetDelimiter(d.Split(' ')[0]); break; }
                    i += 2;
                    continue;
                }
                if (_start && char.IsLetter(c))
                {
                    _start = false;
                    int e = WordEnd(line, i);
                    _head = _prev = line.Substring(i, e - i).ToUpperInvariant();
                    if (_head == "DELIMITER")
                    {
                        var d = line.Substring(e).Trim();
                        if (d != "") SetDelimiter(d.Split(' ', '\t')[0]);
                        EndStatement();
                        break;
                    }
                    if (DropStatement(line, e, ref dropAtEol))
                    {
                        if (Abort) return "";
                        _drop = true;
                        drop = _exec && execAt >= 0 ? execAt : i;
                        if (execAt >= 0 && _exec) _exec = false;
                    }
                    i = e;
                    continue;
                }
                _start = false;
                if (c == '\'' || c == '"')
                {
                    if (_head == "SET" && drop < 0)
                    {
                        // session variables are the one place where a quoted value is SQL, not data
                        int e = line.IndexOf(c, i + 1);
                        if (e > 0)
                        {
                            var value = line.Substring(i + 1, e - i - 1);
                            var fixedValue = SessionValue(line, value);
                            if (fixedValue != value) { replace(i + 1, e, fixedValue); i = e + 1; continue; }
                        }
                    }
                    _quote = c;
                    i++;
                    continue;
                }
                if (c == '`')
                {
                    if (_single && !_data && drop < 0 && _databases.Count > 0)
                    {
                        int after = Qualifier(line, i);
                        if (after > i) { replace(i, after, ""); i = after; continue; }
                    }
                    _quote = c;
                    i++;
                    continue;
                }
                if (!_data && IsWordChar(c))
                {
                    int e = WordEnd(line, i);
                    var word = line.Substring(i, e - i);
                    if (drop < 0)
                    {
                        if (e - i >= 9 && (word.IndexOf("_0900_", StringComparison.OrdinalIgnoreCase) >= 0 || word.IndexOf("uca1400", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            var known = MapCollation(word);
                            if (known != word) replace(i, e, known);
                        }
                        else if (!_named && (_head == "CREATE" || _head == "ALTER") && word.Equals("DEFINER", StringComparison.OrdinalIgnoreCase))
                        {
                            var m = Definer.Match(line, i);
                            if (m.Success && RemoveDefiner(line, m)) { replace(i, i + m.Length, ""); i += m.Length; continue; }
                        }
                    }
                    var up = word.ToUpperInvariant();
                    if ((_head == "INSERT" || _head == "REPLACE") && (up == "VALUES" || up == "VALUE")) _data = true;
                    if (up == "TABLE" || up == "VIEW" || up == "TRIGGER" || up == "PROCEDURE" || up == "FUNCTION" || up == "EVENT") _named = true;
                    if (up != "IF" && up != "NOT" && up != "IGNORE") _prev = up;
                    i = e;
                    continue;
                }
                if (c == '(' && (_head == "INSERT" || _head == "REPLACE")) _data = true;
                i++;
            }

            if (drop >= 0)
            {
                replace(drop, n, "");
                if (dropAtEol) EndStatement();
            }
            else if (_head == "USE" && _quote == 0 && !_comment && BareUse.IsMatch(line))
            {
                // "use x" without a delimiter is a client command, and those are switched off: it has to be a statement
                int cr = n > 0 && line[n - 1] == '\r' ? n - 1 : n;
                replace(cr, cr, _delim);
                EndStatement();
            }
            if (cut == null) return line;
            cut.Append(line, copied, n - copied);
            var result = cut.ToString();
            return result.Trim().Length == 0 ? "" : result;
        }

        void EndStatement()
        {
            _start = true;
            _head = _prev = "";
            _data = _drop = _named = false;
        }

        static bool IsWordChar(char c) { return char.IsLetterOrDigit(c) || c == '_' || c == '$'; }

        /// <summary>A delimiter such as "$$" ends a word although '$' may be part of one ("END$$").</summary>
        bool AtDelimiter(string s, int i) { return s[i] == _delim[0] && string.CompareOrdinal(s, i, _delim, 0, _delim.Length) == 0; }

        int WordEnd(string s, int i)
        {
            while (i < s.Length && IsWordChar(s[i]) && !AtDelimiter(s, i)) i++;
            return i;
        }

        /// <summary>Is the statement that starts here one that must not reach the server?</summary>
        bool DropStatement(string line, int afterHead, ref bool dropAtEol)
        {
            int start = afterHead - _head.Length;
            // GTID sets and binary log switches of the source server fail here (no GTID mode, no right to change them)
            if (_head == "SET") return ServerOnly.IsMatch(line, start);
            if (!_single || (_head != "USE" && _head != "CREATE" && _head != "DROP" && _head != "ALTER")) return false;
            int at = afterHead;
            if (_head == "USE")
            {
                var name = NextName(line, ref at);
                if (name == null) return false;
                Seen(name);
                // without a delimiter "use x" is a client command that ends with the line
                dropAtEol = line.IndexOf(_delim, at, StringComparison.Ordinal) < 0;
                return true;
            }
            var what = NextName(line, ref at);
            if (what == null || !(what.Equals("DATABASE", StringComparison.OrdinalIgnoreCase) || what.Equals("SCHEMA", StringComparison.OrdinalIgnoreCase))) return false;
            if (_head == "CREATE")
            {
                var name = NextName(line, ref at);
                while (name != null && (name.Equals("IF", StringComparison.OrdinalIgnoreCase) || name.Equals("NOT", StringComparison.OrdinalIgnoreCase) || name.Equals("EXISTS", StringComparison.OrdinalIgnoreCase)))
                    name = NextName(line, ref at);
                if (name != null) Seen(name);
            }
            return true;
        }

        void Seen(string name)
        {
            // the text may be bytes read as Latin-1: show the name as the UTF-8 it usually is
            if (name.Any(c => c > 127) && name.All(c => c < 256)) name = Encoding.UTF8.GetString(name.Select(c => (byte)c).ToArray());
            if (!_databases.Contains(name, StringComparer.OrdinalIgnoreCase)) _databases.Add(name);
            if (_databases.Count > 1) Abort = true;
        }

        /// <summary>The next word or `name` on this line, stepping over comments and /*! markers; null when there is none.</summary>
        string NextName(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '*' && i + 1 < s.Length && s[i + 1] == '/') { i += 2; continue; }
                if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
                {
                    int m = i + 2;
                    if (m < s.Length && s[m] == 'M') m++;
                    if (m < s.Length && s[m] == '!')
                    {
                        for (m++; m < s.Length && char.IsDigit(s[m]); m++) { }
                        i = m;
                        continue;
                    }
                    int e = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (e < 0) return null;
                    i = e + 2;
                    continue;
                }
                if (c == '`' || c == '"' || c == '\'') return Quoted(s, ref i);
                // names may hold '-' or non-ASCII letters when typed by hand
                int from = i;
                while (i < s.Length && (IsWordChar(s[i]) || s[i] == '-' || s[i] > 127) && !AtDelimiter(s, i)) i++;
                return i > from ? s.Substring(from, i - from) : null;
            }
            return null;
        }

        /// <summary>A quoted name starting at i (quote doubled inside); i ends behind it. null when it is not closed here.</summary>
        static string Quoted(string s, ref int i)
        {
            char q = s[i];
            var name = new StringBuilder();
            for (int k = i + 1; k < s.Length; k++)
            {
                if (s[k] != q) { name.Append(s[k]); continue; }
                if (k + 1 < s.Length && s[k + 1] == q) { name.Append(q); k++; continue; }
                i = k + 1;
                return name.ToString();
            }
            return null;
        }

        /// <summary>
        /// `olddb`. in front of an object name: the position behind the dot when it is to be removed, otherwise i. Only where an
        /// object name stands (after INTO, TABLE, FROM ...) or in db.table.column: a table may be called like its database.
        /// </summary>
        int Qualifier(string line, int i)
        {
            int at = i;
            var name = Quoted(line, ref at);
            if (name == null || at + 1 >= line.Length || line[at] != '.') return i;
            if (name.Any(c => c > 127) && name.All(c => c < 256)) name = Encoding.UTF8.GetString(name.Select(c => (byte)c).ToArray());
            if (!_databases.Contains(name, StringComparer.OrdinalIgnoreCase)) return i;
            switch (_prev)
            {
                case "INTO": case "TABLE": case "TABLES": case "FROM": case "JOIN": case "UPDATE": case "VIEW": case "REFERENCES":
                case "EXISTS": case "TRIGGER": case "PROCEDURE": case "FUNCTION": case "EVENT": case "INSERT": case "REPLACE":
                    return at + 1;
                case "ON":
                    if (_head == "CREATE") return at + 1;
                    break;
            }
            int next = at + 1;
            if (line[next] == '`' && Quoted(line, ref next) != null && next < line.Length && line[next] == '.') return at + 1;
            return i;
        }

        bool RemoveDefiner(string line, Match m)
        {
            if (_single) return true;
            // whole-server dumps keep their definers; only the throw-away accounts of "My own files" do not exist elsewhere.
            // Events stay as they are: without their definer they do not run, which is better than running as root.
            var user = m.Groups["user"].Value.Trim('`', '\'', '"');
            if (!Database.IsImportUser(user)) return false;
            int at = m.Index + m.Length;
            var next = NextName(line, ref at);
            return next == null || !next.Equals("EVENT", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>A quoted value in a SET statement: unknown collations and sql_mode names the target refuses.</summary>
        string SessionValue(string line, string value)
        {
            if (!_toMaria && _ver.Major >= 8 && value.IndexOf("NO_AUTO_CREATE_USER", StringComparison.OrdinalIgnoreCase) >= 0 &&
                line.IndexOf("sql_mode", StringComparison.OrdinalIgnoreCase) >= 0)
                return string.Join(",", value.Split(',').Where(m => !m.Trim().Equals("NO_AUTO_CREATE_USER", StringComparison.OrdinalIgnoreCase)));
            return MapCollation(value);
        }

        /// <summary>The name itself when the target knows it, otherwise the nearest collation every server has.</summary>
        string MapCollation(string name)
        {
            var m = Collation.Match(name);
            if (!m.Success) return name;
            var low = name.ToLowerInvariant();
            bool uca1400 = low.Contains("uca1400");
            // MariaDB 10.10+ has uca1400, MySQL 8+ has 0900; neither is safe to assume on the other side
            if (uca1400 ? _toMaria && _ver >= new Version(10, 10) : !_toMaria && _ver.Major >= 8) return name;
            var cs = m.Groups["cs"].Success ? m.Groups["cs"].Value.ToLowerInvariant() : "utf8mb4";
            if (low.EndsWith("_bin") || low.EndsWith("_as_cs")) return cs + "_bin";
            if (cs == "utf8" || cs == "utf8mb3") return cs + "_general_ci";
            if (low.Contains("_turkish_") || low.Contains("_tr_0900")) return cs + "_turkish_ci";
            return cs + "_unicode_ci";
        }
    }
}
