using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Portly.Config;
using Portly.Core;
using Portly.Services;

namespace Portly.Tools
{
    /// <summary>
    /// New project > "My own files": a folder or .zip with a finished site (and optionally its .sql dump) becomes a
    /// project. ("Importer" is something else: moving over from Laragon / XAMPP.)
    /// The files are put together in a dot-folder inside the projects folder, which is never listed as a site, and renamed
    /// into place at the end: a half-copied project is never served and a cancel leaves nothing behind.
    /// </summary>
    public static class ProjectImport
    {
        /// <summary>What was found in the chosen folder / .zip. Made by Inspect, which only reads.</summary>
        public class Source
        {
            public string Path;
            public bool IsZip;
            /// <summary>Folder inside the source that becomes the project, with '/' ("" = the top; e.g. "backup/public_html").</summary>
            public string ContentRoot = "";
            /// <summary>The website folder inside ContentRoot, when a folder above it is copied ("" = ContentRoot is it).</summary>
            internal string WebFolder = "";
            /// <summary>Files and bytes below ContentRoot (what will be copied).</summary>
            public long Files, Bytes;
            /// <summary>.sql / .sql.gz files found in the source, the best guess first: a full path, or the entry name for a zip.</summary>
            public List<string> SqlCandidates = new List<string>();
            public string SuggestedName = "";
            /// <summary>Already a project in the projects folder: it stays where it is, only database and settings are done.</summary>
            public bool InPlace;
            /// <summary>InPlace: its site name ("shop" or "group/shop").</summary>
            public string InPlaceSite;
            /// <summary>False: no index file or framework file was found (the window asks before going on).</summary>
            public bool LooksLikeSite = true;
            /// <summary>Hosting account: what lies next to the website folder, looks like a part of the site and is not copied.</summary>
            public List<string> LeftOut = new List<string>();
            public ProjectConfig Config = new ProjectConfig();
            /// <summary>Why it cannot be used (translated), or null.</summary>
            public string Problem;
        }

        public class Options
        {
            public Source Source;
            public string Name, Parent;
            /// <summary>A .sql / .sql.gz / .zip on disk, or one of Source.SqlCandidates, or null.</summary>
            public string SqlFile;
            public bool CreateDb;
            public string DbName;
            /// <summary>Write the database details into wp-config.php / .env (only when Source.Config.CanPatch).</summary>
            public bool PatchConfig;
            /// <summary>WordPress with a dump: replace the old site address by the local one.</summary>
            public bool WpReplaceUrl;
        }

        public class Result
        {
            /// <summary>"shop" or "parent/shop".</summary>
            public string SiteName;
            public string Url, DbName, PatchedFile, BackupFile;
            public long Files;
            public List<string> Skipped = new List<string>();
            /// <summary>Translated hints (.htaccess, PHP version, addresses ...).</summary>
            public List<string> Notes = new List<string>();
            public SqlImport.Result Sql;
            /// <summary>The whole result as text for the user, in the UI language.</summary>
            public string Text = "";
        }

        /// <summary>step: already translated text; done / total in bytes (total 0 = unknown).</summary>
        public delegate void ProgressHandler(string step, long done, long total);

        const string StagingPrefix = ".portly-import-", TempPrefix = "own-import-";
        static readonly Regex StagingName = new Regex(@"^\.portly-import-[0-9a-f]{8}$");
        static readonly string[] WebFolders = { "public_html", "httpdocs", "htdocs", "www", "html" };
        static readonly string[] SqlFolders = { "sql", "db", "database", "backup", "mysql", "install" };
        // folders of a hosting account (cPanel, Plesk, DirectAdmin). Most are ordinary words a program can use too, so
        // they count only when the folder is not a project by itself; ".cpanel" always does
        static readonly string[] HostingMarkers = { ".ssh", "access-logs", "imap", "error_docs", "statistics", "anon_ftp", "web_users", "mail", "domains" };
        // together with a website folder these win over an index file next to it
        static readonly string[] AccountOnly = { ".ssh", "access-logs" };
        // next to a website folder, these are never a part of the site (dot folders are not either)
        static readonly HashSet<string> NotSiteCode = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mail", "logs", "log", "error_docs", "conf", "etc", "ssl", "tmp", "cgi-bin", "statistics", "stats", "access-logs", "imap",
            "domains", "private", "private_html", "backup", "backups", "public_ftp", "anon_ftp", "web_users", "softaculous_backups", "perl5",
        };
        static readonly string[] SystemDatabases = { "mysql", "information_schema", "performance_schema", "sys" };

        // ------------------------------------------------------------------ the parts the tests replace

        /// <summary>The database server, as far as the import needs it.</summary>
        internal class Server
        {
            public virtual bool Running { get { return ServiceManager.MySql.State == ServiceState.Running; } }
            public virtual bool Exists(string name) { return Database.Exists(name); }
            public virtual List<string> Databases() { return Database.ListDatabases(); }
            public virtual string CreateNew(string name) { return Database.CreateNewDatabase(name); }
            public virtual string Create(string name) { return Database.CreateDatabase(name); }
            public virtual string Drop(string name)
            {
                if (!Database.IsValidName(name)) return I18n.T("err.dbName");
                var r = Database.Sql("DROP DATABASE IF EXISTS `" + name + "`;", 600000);
                return r.Ok ? null : Database.Clean(r);
            }
            public virtual string CreateImportUser(string db, out string user, out string password) { return Database.CreateImportUser(db, out user, out password); }
            public virtual void DropImportUser(string user) { Database.DropImportUser(user); }
            public virtual void DropStaleImportUsers() { Database.DropStaleImportUsers(); }
            public virtual string ForeignKind(string file) { return SqlImport.ForeignKind(file); }
            public virtual SqlImport.Result Import(string file, string database, Action<long, long> progress, CancellationToken ct, SqlImport.ImportOptions options)
            {
                return SqlImport.Run(file, database, true, progress, ct, options);
            }
        }

        internal static Server Db = new Server();
        /// <summary>WP-CLI in a folder: (folder, arguments, log, cancel) -> exit code and output.</summary>
        internal static Func<string, string, Action<string>, CancellationToken, Task<RunResult>> Wp = Deploy.WpAsync;
        internal static Func<string, long> FreeSpace = FreeSpaceOf;

        static long FreeSpaceOf(string folder)
        {
            try { return new DriveInfo(OS.IsWindows ? Path.GetPathRoot(folder) : folder).AvailableFreeSpace; }
            catch { return long.MaxValue; }   // a network share and the like: it cannot be asked
        }

        // ------------------------------------------------------------------ looking at the source

        /// <summary>Folders of a source, listed on demand.</summary>
        abstract class Tree
        {
            public abstract IEnumerable<string> Folders(string folder);
            public abstract IEnumerable<string> FileNames(string folder);
            public abstract long Size(string file);

            public bool HasFile(string path)
            {
                var i = path.LastIndexOf('/');
                var name = path.Substring(i + 1);
                return FileNames(i < 0 ? "" : path.Substring(0, i)).Contains(name, PathRules.Comparer);
            }

            public static string Join(string folder, string name) { return folder == "" ? name : folder + "/" + name; }

            public bool LooksLikeProject(string folder) { return Sites.LooksLikeProject((string p) => HasFile(Join(folder, p))); }

            public bool HasIndex(string folder) { return FileNames(folder).Any(IsIndex); }
        }

        static bool IsIndex(string file)
        {
            return file.Equals("index.php", StringComparison.OrdinalIgnoreCase) || file.Equals("index.html", StringComparison.OrdinalIgnoreCase)
                || file.Equals("index.htm", StringComparison.OrdinalIgnoreCase);
        }

        class DiskTree : Tree
        {
            readonly string _dir;
            readonly Dictionary<string, Tuple<List<string>, List<string>>> _cache = new Dictionary<string, Tuple<List<string>, List<string>>>();
            public DiskTree(string dir) { _dir = dir; }

            public string Full(string path) { return path == "" ? _dir : Path.Combine(_dir, path.Replace('/', Path.DirectorySeparatorChar)); }

            Tuple<List<string>, List<string>> Of(string folder)
            {
                Tuple<List<string>, List<string>> t;
                if (_cache.TryGetValue(folder, out t)) return t;
                t = Tuple.Create(new List<string>(), new List<string>());
                try
                {
                    foreach (var e in new DirectoryInfo(Full(folder)).GetFileSystemInfos())
                    {
                        if (SafeZip.IsJunk(e.Name) || IsLink(e)) continue;
                        (e is DirectoryInfo ? t.Item1 : t.Item2).Add(e.Name);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return _cache[folder] = t;
            }

            public override IEnumerable<string> Folders(string folder) { return Of(folder).Item1; }
            public override IEnumerable<string> FileNames(string folder) { return Of(folder).Item2; }
            public override long Size(string file) { try { return new FileInfo(Full(file)).Length; } catch { return 0; } }
        }

        class ZipTree : Tree, ProjectConfig.IFiles
        {
            readonly SafeZip.Reader _zip;
            readonly string _root;
            readonly Dictionary<string, HashSet<string>> _folders = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            readonly Dictionary<string, Dictionary<string, long>> _files = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);

            public ZipTree(SafeZip.Reader zip, string root = "")
            {
                _zip = zip;
                _root = root;
                foreach (var f in zip.Files.Where(f => !f.IsLink))
                {
                    var i = f.Name.LastIndexOf('/');
                    var folder = i < 0 ? "" : f.Name.Substring(0, i);
                    Add(folder);
                    Dictionary<string, long> list;
                    if (!_files.TryGetValue(folder, out list)) _files[folder] = list = new Dictionary<string, long>(StringComparer.Ordinal);
                    list[f.Name.Substring(i + 1)] = f.Size;
                }
                foreach (var f in zip.Folders) Add(f);
            }

            void Add(string folder)
            {
                while (folder != "")
                {
                    var i = folder.LastIndexOf('/');
                    var parent = i < 0 ? "" : folder.Substring(0, i);
                    HashSet<string> list;
                    if (!_folders.TryGetValue(parent, out list)) _folders[parent] = list = new HashSet<string>(StringComparer.Ordinal);
                    if (!list.Add(folder.Substring(i + 1))) return;
                    folder = parent;
                }
            }

            public override IEnumerable<string> Folders(string folder) { HashSet<string> l; return _folders.TryGetValue(folder, out l) ? (IEnumerable<string>)l : new string[0]; }
            public override IEnumerable<string> FileNames(string folder) { Dictionary<string, long> l; return _files.TryGetValue(folder, out l) ? (IEnumerable<string>)l.Keys : new string[0]; }
            public override long Size(string file)
            {
                var item = _zip.Find(file);
                return item == null ? 0 : item.Size;
            }

            // the settings files, read relative to the folder that becomes the project
            byte[] ProjectConfig.IFiles.Read(string path, int maxBytes) { return _zip.Read(Join(_root, path), maxBytes); }
            IEnumerable<string> ProjectConfig.IFiles.FileNames(string folder) { return FileNames(folder == "" ? _root : Join(_root, folder)); }
            IEnumerable<string> ProjectConfig.IFiles.FolderNames() { return Folders(_root); }
            public ZipTree At(string root) { return new ZipTree(_zip, root); }
        }

        static bool IsLink(FileSystemInfo e)
        {
            try
            {
                if ((e.Attributes & FileAttributes.ReparsePoint) == 0) return false;
#if !NETFRAMEWORK
                // cloud folders (OneDrive) are reparse points too, but not links: their files are copied
                return e.LinkTarget != null;
#else
                return true;
#endif
            }
            catch { return true; }
        }

        /// <summary>The path with every link on the way replaced by its target.</summary>
        static string RealPath(string path) { return RealPath(path, 0); }

        static string RealPath(string path, int depth)
        {
#if !NETFRAMEWORK
            try
            {
                var root = Path.GetPathRoot(path);
                var current = root;
                foreach (var part in path.Substring(root.Length).Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, part);
                    var info = new DirectoryInfo(current);
                    if (info.Exists && info.LinkTarget != null)
                    {
                        var target = info.ResolveLinkTarget(true);
                        // the target can lie behind a link itself (macOS: /var is /private/var)
                        if (target != null) current = depth < 20 ? RealPath(target.FullName, depth + 1) : target.FullName;
                    }
                }
                return current;
            }
            catch { return path; }
#else
            return path;
#endif
        }

        static string Normal(string path)
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full) ?? "";
            return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
        }

        public static Source Inspect(string path, CancellationToken ct)
        {
            var src = new Source { Path = path };
            try
            {
                ct.ThrowIfCancellationRequested();
                src.Path = Normal(path);
                if (Directory.Exists(src.Path)) InspectFolder(src, ct);
                else if (File.Exists(src.Path) && src.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) InspectZip(src, ct);
                else src.Problem = I18n.T("project.own.badSource", src.Path);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // SafeZip's messages are complete sentences already
                src.Problem = src.IsZip ? ex.Message : I18n.T("project.own.badSource", ex.Message);
            }
            return src;
        }

        static void InspectZip(Source src, CancellationToken ct)
        {
            src.IsZip = true;
            using (var zip = new SafeZip.Reader(src.Path, ct))
            {
                var tree = new ZipTree(zip);
                FindContentRoot(src, tree);
                if (src.Problem != null) return;
                var prefix = src.ContentRoot == "" ? "" : src.ContentRoot + "/";
                foreach (var f in zip.Files)
                {
                    if (f.IsLink || !f.Name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    src.Files++;
                    src.Bytes += f.Size;
                }
                if (src.Files == 0) { src.Problem = I18n.T("project.own.badEmpty"); return; }
                ct.ThrowIfCancellationRequested();
                src.Config = ProjectConfig.Detect(tree.At(src.ContentRoot));
                src.SqlCandidates = FindSql(tree, src.ContentRoot, src.Config.DbName);
            }
            src.SuggestedName = SuggestName(src.Path);
        }

        static void InspectFolder(Source src, CancellationToken ct)
        {
            if (!CheckPlace(src)) return;
            var tree = new DiskTree(src.Path);
            new DirectoryInfo(src.Path).GetFileSystemInfos();   // a folder that cannot be read is a problem, not an empty one
            if (src.InPlace) src.LooksLikeSite = tree.LooksLikeProject("") || WebRootOf(tree, "") != null;
            else FindContentRoot(src, tree);
            if (src.Problem != null) return;

            var dir = tree.Full(src.ContentRoot);
            Walk(dir, ct, null, (file, rel) => { src.Files++; src.Bytes += file.Length; }, rel => { });
            if (src.Files == 0) { src.Problem = I18n.T("project.own.badEmpty"); return; }
            src.Config = ProjectConfig.Detect(dir);
            src.SqlCandidates = FindSql(tree, src.ContentRoot, src.Config.DbName)
                .Select(p => tree.Full(p)).ToList();
            src.SuggestedName = src.InPlace ? src.InPlaceSite.Substring(src.InPlaceSite.LastIndexOf('/') + 1) : SuggestName(src.Path);
        }

        /// <summary>Where the folder lies: refused places, or an existing project that stays where it is.</summary>
        static bool CheckPlace(Source src)
        {
            var root = Normal(Settings.Current.DocumentRoot);
            var realRoot = RealPath(root);
            var real = RealPath(src.Path);

            if (PathRules.IsUnder(root, src.Path) || PathRules.IsUnder(realRoot, real)) return Refuse(src, "project.own.badRoot");

            string inside = PathRules.IsUnder(src.Path, root) ? PathRules.RelativeTo(src.Path, root)
                : PathRules.IsUnder(real, realRoot) ? PathRules.RelativeTo(real, realRoot) : null;
            if (inside != null) return CheckInPlace(src, root, inside.Split('/'));

            foreach (var own in new[] { Paths.Root, Paths.AppDir })
                if (PathRules.IsUnder(src.Path, own) || PathRules.IsUnder(real, RealPath(own)) || PathRules.IsUnder(own, src.Path))
                    return Refuse(src, "project.own.badPortly");
            return true;
        }

        static bool Refuse(Source src, string key)
        {
            src.Problem = I18n.T(key);
            return false;
        }

        static bool CheckInPlace(Source src, string root, string[] parts)
        {
            // the names as they are on disk: sites.ini and the address use them
            var dir = root;
            for (int i = 0; i < parts.Length; i++)
            {
                var found = Directory.GetDirectories(dir).Select(Path.GetFileName).FirstOrDefault(n => string.Equals(n, parts[i], PathRules.Comparison));
                if (found == null) return Refuse(src, "project.own.badNested");
                parts[i] = found;
                dir = Path.Combine(dir, found);
                if (found.StartsWith(".") || found.StartsWith("$")) return Refuse(src, "project.own.badNested");
            }
            var name = string.Join("/", parts);
            if (!Sites.IsValidName(parts[parts.Length - 1]))
            {
                src.Problem = I18n.T("project.own.badSource", I18n.T("err.projectName"));
                return false;
            }
            var sites = Sites.ScanAll();
            var site = sites.FirstOrDefault(s => PathRules.Same(s.Folder, dir));
            if (parts.Length == 1)
            {
                // a folder that only holds other projects is not a project
                if (site != null && site.IsGroup && !Sites.LooksLikeProject(dir)) return Refuse(src, "project.own.badGroup");
            }
            else if (parts.Length != 2 || site == null) return Refuse(src, "project.own.badNested");
            src.InPlace = true;
            src.InPlaceSite = site != null ? site.Name : name;
            return true;
        }

        /// <summary>
        /// The folder a site like this is served from when Sites would not find it by itself ("" = nothing to set, null =
        /// no page found). web: the website folder, when a folder above it is copied because of the code next to it.
        /// </summary>
        static string WebRootOf(Tree tree, string web)
        {
            if (web != "")
            {
                // a folder deep down (docs/html) below a top that has its own pages and no private files: the top is the site
                if (web.IndexOf('/') > 0 && HasOwnPages(tree)) return "";
                // never the folder above: the code and settings there are not for visitors
                return FrontOf(tree, web) ?? web;
            }
            if (tree.HasIndex("")) return "";
            if (new[] { "public", "web", "webroot", "public_html" }.Any(tree.HasIndex)) return "";
            return tree.Folders("").Where(f => WebFolders.Contains(f, StringComparer.OrdinalIgnoreCase)).Select(f => FrontOf(tree, f)).FirstOrDefault(f => f != null);
        }

        /// <summary>The folder itself or its front-controller folder (Laravel in httpdocs: httpdocs/public), or null.</summary>
        static string FrontOf(Tree tree, string folder)
        {
            if (tree.HasIndex(folder)) return folder;
            return tree.Folders(folder).Where(f => new[] { "public", "web", "webroot" }.Contains(f, StringComparer.OrdinalIgnoreCase))
                .Select(f => Tree.Join(folder, f)).FirstOrDefault(tree.HasIndex);
        }

        static bool HasOwnPages(Tree tree)
        {
            var files = tree.FileNames("").ToList();
            if (files.Any(f => f.Equals(".env", StringComparison.OrdinalIgnoreCase) || f.Equals("composer.json", StringComparison.OrdinalIgnoreCase))) return false;
            return files.Any(f => f.Equals(".htaccess", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".php", StringComparison.OrdinalIgnoreCase));
        }

        static void FindContentRoot(Source src, Tree tree)
        {
            var current = "";
            // one folder that wraps everything (with at most a dump or a note next to it)
            for (int depth = 0; depth < 3; depth++)
            {
                if (tree.LooksLikeProject(current) && !IsHostingHome(tree, current)) break;
                var folders = tree.Folders(current).ToList();
                if (folders.Count != 1 || !tree.FileNames(current).All(IsSideFile)) break;
                current = Tree.Join(current, folders[0]);
            }

            var web = "";
            if (!tree.LooksLikeProject(current) || IsHostingHome(tree, current))
            {
                var found = new List<string>();
                SearchWebFolders(tree, current, 1, found);
                // "www" is the other name of public_html (a link on the server, a second copy once unpacked)
                found.RemoveAll(w => Name(w).Equals("www", StringComparison.OrdinalIgnoreCase)
                    && found.Any(p => Parent(p) == Parent(w) && Name(p).Equals("public_html", StringComparison.OrdinalIgnoreCase)));
                if (found.Count == 1)
                {
                    current = found[0];
                    var parent = Parent(current);
                    // in a hosting account never more than the website folder: the rest of it is mail and keys
                    if (InHostingAccount(tree, parent)) src.LeftOut = CodeNextTo(tree, parent, Name(current));
                    else
                    {
                        // code next to the website folder, on any level above it, belongs to the site: take it from there
                        for (var level = found[0]; level != ""; level = Parent(level))
                        {
                            if (IsServerInstall(tree, Parent(level))) break;
                            if (CodeNextTo(tree, Parent(level), Name(level)).Count > 0) current = Parent(level);
                        }
                        if (current != found[0]) web = current == "" ? found[0] : found[0].Substring(current.Length + 1);
                    }
                }
                else if (IsHostingHome(tree, current) && !IsProjectItself(tree, current))
                {
                    src.Problem = found.Count == 0 ? I18n.T("project.own.badHostingNone")
                        : I18n.T("project.own.badHosting", string.Join(", ", found.Take(5)));
                    return;
                }
            }
            src.ContentRoot = current;
            src.WebFolder = web;
            src.LooksLikeSite = tree.LooksLikeProject(current) || WebRootOf(Below(tree, current), web) != null;
        }

        static Tree Below(Tree tree, string folder) { return folder == "" ? tree : new SubTree(tree, folder); }

        class SubTree : Tree
        {
            readonly Tree _tree;
            readonly string _folder;
            public SubTree(Tree tree, string folder) { _tree = tree; _folder = folder; }
            string At(string f) { return f == "" ? _folder : Join(_folder, f); }
            public override IEnumerable<string> Folders(string folder) { return _tree.Folders(At(folder)); }
            public override IEnumerable<string> FileNames(string folder) { return _tree.FileNames(At(folder)); }
            public override long Size(string file) { return _tree.Size(At(file)); }
        }

        static bool IsSideFile(string name)
        {
            var n = name.ToLowerInvariant();
            return n.EndsWith(".sql") || n.EndsWith(".sql.gz") || n.EndsWith(".txt") || n.EndsWith(".md") || n.StartsWith("readme");
        }

        static string Parent(string folder) { var i = folder.LastIndexOf('/'); return i < 0 ? "" : folder.Substring(0, i); }

        static string Name(string folder) { return folder.Substring(folder.LastIndexOf('/') + 1); }

        static bool HasProjectFiles(Tree tree, string folder)
        {
            return tree.FileNames(folder).Any(f => IsIndex(f) || new[] { "composer.json", "artisan", "wp-config.php" }.Contains(f, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>A folder that is a project without looking into a public_html: an index, a framework file, public/ ...</summary>
        static bool IsProjectItself(Tree tree, string folder)
        {
            return HasProjectFiles(tree, folder)
                || Sites.LooksLikeProject((string p) => !p.StartsWith("public_html/", StringComparison.Ordinal) && tree.HasFile(Tree.Join(folder, p)));
        }

        /// <summary>A home folder of a hosting account: it may "look like a project" only because of its public_html.</summary>
        static bool IsHostingHome(Tree tree, string folder)
        {
            var folders = tree.Folders(folder).ToList();
            if (folders.Contains(".cpanel", StringComparer.OrdinalIgnoreCase)) return true;
            if (!folders.Any(f => HostingMarkers.Contains(f, StringComparer.OrdinalIgnoreCase))) return false;
            if (!IsProjectItself(tree, folder)) return true;
            return folders.Any(f => AccountOnly.Contains(f, StringComparer.OrdinalIgnoreCase))
                && folders.Where(f => WebFolders.Contains(f, StringComparer.OrdinalIgnoreCase)).Select(f => Tree.Join(folder, f))
                    .Any(w => tree.HasIndex(w) || tree.LooksLikeProject(w));
        }

        static bool InHostingAccount(Tree tree, string folder)
        {
            while (true)
            {
                if (IsHostingHome(tree, folder)) return true;
                if (folder == "") return false;
                folder = Parent(folder);
            }
        }

        /// <summary>A server installation (XAMPP and alike): apache, php ... are not the site.</summary>
        static bool IsServerInstall(Tree tree, string folder)
        {
            var folders = tree.Folders(folder).ToList();
            return folders.Contains("apache", StringComparer.OrdinalIgnoreCase)
                && folders.Any(f => f.Equals("php", StringComparison.OrdinalIgnoreCase) || f.Equals("mysql", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Folders with PHP files (within two levels) and PHP / settings files next to a website folder.</summary>
        static List<string> CodeNextTo(Tree tree, string parent, string web)
        {
            if (IsServerInstall(tree, parent)) return new List<string>();
            var folders = tree.Folders(parent).ToList();
            Func<string, bool> php = f => f.EndsWith(".php", StringComparison.OrdinalIgnoreCase);
            var found = folders.Where(f => !f.Equals(web, StringComparison.Ordinal) && !f.StartsWith(".") && !NotSiteCode.Contains(f) && !WebFolders.Contains(f, StringComparer.OrdinalIgnoreCase))
                .Where(f =>
                {
                    var path = Tree.Join(parent, f);
                    return tree.FileNames(path).Any(php) || tree.Folders(path).Any(sub => tree.FileNames(Tree.Join(path, sub)).Any(php));
                })
                .Select(f => f + "/").ToList();
            found.AddRange(tree.FileNames(parent).Where(f => php(f) || f.Equals("composer.json", StringComparison.OrdinalIgnoreCase) || f.Equals(".env", StringComparison.OrdinalIgnoreCase)));
            found.Sort(StringComparer.OrdinalIgnoreCase);
            return found;
        }

        static void SearchWebFolders(Tree tree, string folder, int level, List<string> found)
        {
            foreach (var name in tree.Folders(folder))
            {
                if (name.StartsWith(".") || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || name.Equals("vendor", StringComparison.OrdinalIgnoreCase)) continue;
                var path = Tree.Join(folder, name);
                if (WebFolders.Contains(name, StringComparer.OrdinalIgnoreCase) && (tree.HasIndex(path) || tree.LooksLikeProject(path))) found.Add(path);
                else if (level < 3 && !name.Equals("mail", StringComparison.OrdinalIgnoreCase)) SearchWebFolders(tree, path, level + 1, found);
            }
        }

        /// <summary>Dumps at the top, next to the website folder, inside it, and in the usual database folders.</summary>
        static List<string> FindSql(Tree tree, string contentRoot, string configName)
        {
            var places = new List<string> { "" };
            var i = contentRoot.LastIndexOf('/');
            if (i > 0) places.Add(contentRoot.Substring(0, i));
            if (contentRoot != "") places.Add(contentRoot);
            // the wrapping folder(s) above
            for (var j = contentRoot.IndexOf('/'); j > 0; j = contentRoot.IndexOf('/', j + 1)) places.Add(contentRoot.Substring(0, j));
            var found = new List<string>();
            foreach (var place in places.Distinct())
            {
                Action<string> look = folder =>
                {
                    foreach (var f in tree.FileNames(folder))
                        if (f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".sql.gz", StringComparison.OrdinalIgnoreCase))
                        {
                            var path = Tree.Join(folder, f);
                            if (!found.Contains(path)) found.Add(path);
                        }
                };
                look(place);
                foreach (var sub in tree.Folders(place).Where(s => SqlFolders.Contains(s, StringComparer.OrdinalIgnoreCase)))
                    look(Tree.Join(place, sub));
            }
            // named like the database of the settings file first; installer schemas last; then the largest
            return found.OrderByDescending(f => configName != "" && Path.GetFileName(f).StartsWith(configName + ".", StringComparison.OrdinalIgnoreCase))
                .ThenBy(f => f.IndexOf("install/", StringComparison.OrdinalIgnoreCase) >= 0)
                .ThenByDescending(tree.Size)
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Every file below dir, in order. Links are never followed; they and unreadable folders go to skipped.
        /// </summary>
        static void Walk(string dir, CancellationToken ct, Action<DirectoryInfo, string> folder, Action<FileInfo, string> file, Action<string> skipped)
        {
            var todo = new Stack<Tuple<DirectoryInfo, string>>();
            todo.Push(Tuple.Create(new DirectoryInfo(dir), ""));
            while (todo.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var next = todo.Pop();
                FileSystemInfo[] entries = null;
                for (int attempt = 0; entries == null; attempt++)
                {
                    try { entries = next.Item1.GetFileSystemInfos(); }
                    catch (Exception ex)
                    {
                        if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                        if (attempt >= 1) { if (next.Item2 == "") throw; break; }
                        Thread.Sleep(200);
                    }
                }
                if (entries == null) { skipped(next.Item2 + "/"); continue; }
                int n = 0;
                foreach (var e in entries)
                {
                    if ((++n & 255) == 0) ct.ThrowIfCancellationRequested();
                    if (SafeZip.IsJunk(e.Name)) continue;
                    var rel = next.Item2 == "" ? e.Name : next.Item2 + "/" + e.Name;
                    if (IsLink(e)) { skipped(rel); continue; }
                    var sub = e as DirectoryInfo;
                    if (sub != null)
                    {
                        if (folder != null) folder(sub, rel);
                        todo.Push(Tuple.Create(sub, rel));
                        continue;
                    }
                    var f = (FileInfo)e;
                    try { var length = f.Length; }
                    catch (IOException) { skipped(rel); continue; }
                    file(f, rel);
                }
            }
        }

        // ------------------------------------------------------------------ names

        static readonly HashSet<string> GenericNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "public_html", "public", "httpdocs", "htdocs", "www", "wwwroot", "html", "backup", "backups", "site", "website", "web",
            "files", "home", "homedir", "tmp", "temp", "download", "downloads", "desktop", "documents", "new-folder", "yeni-klasor",
            "masaustu", "belgeler", "indirilenler", "archive",
        };

        /// <summary>Project name from a folder / zip path: "C:\x\Benim Sitem\public_html" -> "benim-sitem".</summary>
        public static string SuggestName(string path)
        {
            var parts = (path ?? "").Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            if (parts.Count > 0 && parts[0].EndsWith(":")) parts.RemoveAt(0);
            if (parts.Count == 0) return "";
            var last = parts[parts.Count - 1];
            if (last.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) parts[parts.Count - 1] = last.Substring(0, last.Length - 4);
            for (int i = parts.Count - 1; i >= 0 && i >= parts.Count - 3; i--)
            {
                var name = Clean(parts[i]);
                if (name == "" || GenericNames.Contains(name)) continue;
                return Sites.IsValidName(name) ? name : "";
            }
            return "";
        }

        static string Clean(string text)
        {
            // "shop (1)" is how browsers name a second download
            text = Regex.Replace(text, @"\s*\(\d+\)\s*$", "").Trim();
            var sb = new StringBuilder();
            foreach (var c in text.Replace('İ', 'i').Replace('ı', 'i').Replace("ß", "ss").Normalize(NormalizationForm.FormD))
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
                    sb.Append(char.ToLowerInvariant(c));
            var name = sb.ToString().Trim('.');
            // a real domain keeps its dots: the project then opens under that very address
            var domain = Regex.IsMatch(name, @"\.(com|net|org|info|biz|app|dev|xyz|online|site|store|shop|club|pro|[a-z]{2})$");
            if (domain && Sites.IsDomainName(name)) return name;
            name = Regex.Replace(name, "[^a-z0-9_-]+", "-");
            name = Regex.Replace(name, "-{2,}", "-").Trim('-', '_');
            return name.Length > 63 ? name.Substring(0, 63).Trim('-', '_') : name;
        }

        /// <summary>wanted, or the first free wanted_2, wanted_3 ... (names compared without case, at most 64 characters).</summary>
        public static string FreeDbName(string wanted, ICollection<string> existing)
        {
            var taken = new HashSet<string>(existing ?? new string[0], StringComparer.OrdinalIgnoreCase);
            taken.UnionWith(SystemDatabases);
            var name = wanted ?? "";
            if (name.Length > 64) name = name.Substring(0, 64);
            for (int i = 2; taken.Contains(name); i++)
            {
                var end = "_" + i;
                name = (wanted.Length > 64 - end.Length ? wanted.Substring(0, 64 - end.Length) : wanted) + end;
            }
            return name;
        }

        // ------------------------------------------------------------------ checks

        static bool SameZipEntry(Source src, string sql) { return src.IsZip && src.SqlCandidates.Contains(sql); }

        /// <summary>Everything that can be checked before the start; a translated message, or null. Asks the server when CreateDb.</summary>
        public static string Validate(Options o)
        {
            if (o == null || o.Source == null || string.IsNullOrEmpty(o.Source.Path)) return I18n.T("project.own.needSource");
            var src = o.Source;
            if (src.Problem != null) return src.Problem;
            if (src.IsZip ? !File.Exists(src.Path) : !Directory.Exists(src.Path)) return I18n.T("project.own.badSource", src.Path);

            if (!src.InPlace)
            {
                if (!string.IsNullOrEmpty(o.Parent) && (!Sites.IsValidName(o.Parent) || !Directory.Exists(ProjectCreator.BaseDir(o.Parent))))
                    return I18n.T("err.projectName");
                var err = ProjectCreator.ValidateName(o.Name, o.Parent);
                if (err != null) return err;
                // the new folder may not lie inside what is being copied
                if (!src.IsZip && PathRules.IsUnder(RealPath(Normal(ProjectCreator.BaseDir(o.Parent))), RealPath(src.Path)))
                    return I18n.T("project.own.badRoot");
            }

            if (!string.IsNullOrEmpty(o.SqlFile))
            {
                if (!o.CreateDb) return I18n.T("project.own.sqlNeedsDb");
                if (!SameZipEntry(src, o.SqlFile) && !File.Exists(o.SqlFile)) return I18n.T("project.own.sqlMissing", o.SqlFile);
                var lower = o.SqlFile.ToLowerInvariant();
                if (!SqlImport.IsSupported(lower) || lower.EndsWith(".tar.gz")) return I18n.T("project.own.notMysql", Path.GetExtension(lower));
            }

            if (o.CreateDb)
            {
                if (!Database.IsValidName(o.DbName)) return I18n.T("project.own.dbInvalid");
                if (SystemDatabases.Contains(o.DbName, StringComparer.OrdinalIgnoreCase)) return I18n.T("project.own.dbExists", o.DbName);
                if (!Db.Running) return I18n.T("err.mysqlNotRunning");
                if (Db.Exists(o.DbName)) return I18n.T("project.own.dbExists", o.DbName);
            }
            return null;
        }

        // ------------------------------------------------------------------ the import

        /// <summary>
        /// Throws OperationCanceledException after a cancel and Exception (translated message) on failure; both leave no project
        /// folder, no new database and no sites.ini entry behind.
        /// </summary>
        public static Task<Result> RunAsync(Options o, ProgressHandler progress, CancellationToken ct)
        {
            return Task.Run(() => Run(o, progress ?? ((s, d, t) => { }), ct), ct);
        }

        /// <summary>What has to be taken back when the import does not finish.</summary>
        class Undo
        {
            public string Staging, Temp, Database, ImportUser, ConfigFile, ConfigBackup, BackupDir, CaPlugin;
        }

        static async Task<Result> Run(Options o, ProgressHandler progress, CancellationToken ct)
        {
            var err = Validate(o);
            if (err != null) throw new Exception(err);
            ct.ThrowIfCancellationRequested();

            var src = o.Source;
            var parent = src.InPlace || string.IsNullOrEmpty(o.Parent) ? null : o.Parent;
            var res = new Result { SiteName = src.InPlace ? src.InPlaceSite : parent == null ? o.Name : parent + "/" + o.Name };
            var docRoot = Settings.Current.DocumentRoot;
            var target = src.InPlace ? src.Path : Path.Combine(ProjectCreator.BaseDir(parent), o.Name);
            var shortName = res.SiteName.Substring(res.SiteName.LastIndexOf('/') + 1);
            var slash = res.SiteName.IndexOf('/');
            var host = slash < 0 ? Sites.HostFor(shortName) : Sites.ChildHost(shortName, Sites.HostFor(res.SiteName.Substring(0, slash)));
            res.Url = new Site { Name = res.SiteName, Host = host }.PreferredUrl.TrimEnd('/');

            var undo = new Undo();
            bool done = false;
            try
            {
                progress(I18n.T("project.own.counting"), 0, 0);
                if (!src.InPlace) Directory.CreateDirectory(docRoot);
                var sql = o.CreateDb && !string.IsNullOrEmpty(o.SqlFile) ? o.SqlFile : null;
                CheckSpace(src, sql, docRoot, ct);

                // a wrong dump is refused before anything is copied
                if (sql != null)
                {
                    if (SameZipEntry(src, sql))
                    {
                        undo.Temp = Path.Combine(Paths.Tmp, TempPrefix + Guid.NewGuid().ToString("N").Substring(0, 8));
                        var file = Path.Combine(undo.Temp, sql.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? "dump.sql.gz" : "dump.sql");
                        SafeZip.ExtractFile(src.Path, sql, file, null, ct);
                        sql = file;
                    }
                    var foreign = Db.ForeignKind(sql);
                    if (foreign != null) throw new Exception(I18n.T("project.own.notMysql", foreign));
                }

                var dir = target;
                if (!src.InPlace)
                {
                    undo.Staging = dir = Path.Combine(docRoot, StagingPrefix + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Directory.CreateDirectory(dir);
                    if (OS.IsWindows) File.SetAttributes(dir, File.GetAttributes(dir) | FileAttributes.Hidden);
                    if (src.IsZip) Extract(src, dir, res, progress, ct);
                    else Copy(src, dir, res, progress, ct);
                }

                if (o.CreateDb)
                {
                    ct.ThrowIfCancellationRequested();
                    var dbErr = Db.CreateNew(o.DbName);
                    if (dbErr != null) throw new Exception(dbErr);
                    undo.Database = res.DbName = o.DbName;
                    if (sql != null) res.Sql = Import(sql, o.DbName, undo, progress, ct);
                }

                ct.ThrowIfCancellationRequested();
                progress(I18n.T("project.own.finishing"), 0, 0);
                var lines = new List<string>();
                var config = ProjectConfig.Detect(dir);
                if (o.CreateDb) Settle(o, config, dir, res, undo, lines);
                var addressChanged = o.WpReplaceUrl && res.Sql != null && config.Kind == "wordpress" && await ReplaceAddress(config, dir, res, undo, ct);
                ct.ThrowIfCancellationRequested();
                var webRoot = WebRootOf(new DiskTree(dir), src.WebFolder);
                Hints(config, dir, webRoot, res, shortName, addressChanged);
                if (src.LeftOut.Count > 0)
                    res.Notes.Insert(0, I18n.T("project.own.noteOutside", string.Join(", ", src.LeftOut.Take(10)) + (src.LeftOut.Count > 10 ? " ..." : "")));

                bool looks = Sites.LooksLikeProject(dir);

                if (!src.InPlace)
                {
                    Publish(dir, target);
                    undo.Staging = null;
                    try { Register(res.SiteName, parent != null, webRoot, looks, true); }
                    catch
                    {
                        undo.Staging = dir;
                        Publish(target, dir);
                        throw;
                    }
                }
                else Register(res.SiteName, false, webRoot, looks, false);

                done = true;
                res.Text = Describe(o, res, lines);
                Log.Info(I18n.T("log.projectImported", res.SiteName, src.Path));
                return res;
            }
            catch (Exception ex)
            {
                if (done) throw;
                var left = Rollback(undo);
                if (left == null) throw;
                // also after a cancel: the user has to know that a file of theirs is still changed
                throw new Exception(ex is OperationCanceledException ? left : ex.Message + Environment.NewLine + Environment.NewLine + left, ex);
            }
            finally
            {
                if (done && undo.Temp != null) DeleteTree(undo.Temp);
            }
        }

        /// <summary>
        /// Enough room for the files, the database the dump becomes and the copy of a dump that is taken out of the zip.
        /// What lies on the same drive is added up.
        /// </summary>
        static void CheckSpace(Source src, string sql, string docRoot, CancellationToken ct)
        {
            long temp = 0, database = 0;
            if (sql != null)
            {
                try { DumpSize(src, sql, ct, out temp, out database); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Log.Warn(sql + ": " + ex.Message); }   // a damaged file is reported by the import itself
            }
            var needs = new[]
            {
                Tuple.Create(docRoot, src.InPlace ? 0 : src.Bytes + src.Bytes / 10),
                Tuple.Create(Paths.Tmp, temp),
                Tuple.Create(Paths.Data, database),
            };
            foreach (var drive in needs.Where(n => n.Item2 > 0).GroupBy(n => Path.GetPathRoot(Normal(n.Item1)), PathRules.Comparer))
            {
                var needed = drive.Sum(n => n.Item2);
                var free = FreeSpace(Normal(drive.First().Item1));
                if (needed > free) throw new Exception(I18n.T("project.own.noSpace", Units.Bytes(needed), Units.Bytes(free)));
            }
        }

        /// <summary>A rough size of the database, from the dump: a packed one is taken as six times its size.</summary>
        static void DumpSize(Source src, string sql, CancellationToken ct, out long temp, out long database)
        {
            Func<string, long, long> unpacked = (name, size) => name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? size * 6 : size;
            temp = database = 0;
            if (SameZipEntry(src, sql))
            {
                var entry = SafeZip.List(src.Path, ct).FirstOrDefault(e => e.Name == sql);
                if (entry == null) return;
                temp = entry.Size;
                database = unpacked(sql, entry.Size);
            }
            else if (sql.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var entry = SafeZip.List(sql, ct).FirstOrDefault(e => e.Name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".sql.gz", StringComparison.OrdinalIgnoreCase));
                if (entry != null) database = unpacked(entry.Name, entry.Size);
            }
            else database = unpacked(sql, new FileInfo(sql).Length);
        }

        /// <summary>
        /// Loads the dump with a throw-away account that can touch this database only. The account is dropped right after a
        /// good import; after a failure or cancel Rollback drops it, behind the database.
        /// </summary>
        static SqlImport.Result Import(string file, string database, Undo undo, ProgressHandler progress, CancellationToken ct)
        {
            string user, password;
            var err = Db.CreateImportUser(database, out user, out password);
            if (err != null) throw new Exception(err);
            undo.ImportUser = user;
            var r = Db.Import(file, database, (d, t) => progress(I18n.T("project.own.importing", Units.Bytes(d), Units.Bytes(t)), d, t), ct,
                new SqlImport.ImportOptions { User = user, Password = password, SingleDatabase = true });
            if (r.Cancelled) throw new OperationCanceledException(ct);
            ct.ThrowIfCancellationRequested();
            if (r.OtherDatabases != null) throw new Exception(I18n.T("project.own.multiDb", r.OtherDatabases));
            if (!r.Ok) throw new Exception(r.Message);
            DropImportUser(user);
            return r;
        }

        static void DropImportUser(string user)
        {
            try { Db.DropImportUser(user); } catch (Exception ex) { Log.Warn(ex.Message); }
        }

        /// <summary>The project's settings file and the new database: already right, rewritten, or only pointed at.</summary>
        static void Settle(Options o, ProjectConfig config, string dir, Result res, Undo undo, List<string> lines)
        {
            if (config.Engine != "" && config.Engine != "MySQL") { lines.Add(I18n.T("project.own.otherEngine", config.Engine)); return; }
            if (config.File == "") return;
            var password = Settings.Current.MysqlRootPassword;
            var port = Settings.Current.MysqlPort;
            if (config.Matches(dir, o.DbName, "root", password, port)) { lines.Add(I18n.T("project.own.configOk")); return; }
            var where = config.File + (config.Line > 0 ? ":" + config.Line : "");
            if (!o.PatchConfig || !config.CanPatch) { lines.Add(I18n.T("project.own.configFound", where)); return; }

            var backupDir = Path.Combine(Paths.Backup, "projects", res.SiteName.Replace('/', Path.DirectorySeparatorChar), DateTime.Now.ToString("yyyy-MM-dd_HHmmss"));
            undo.BackupDir = backupDir;
            string backup;
            var err = config.Patch(dir, o.DbName, "root", password, port, config.Kind == "env" ? res.Url : null, backupDir, out backup);
            if (err != null && backup == null) { lines.Add(I18n.T("project.own.patchFailed", config.File, err)); return; }
            if (o.Source.InPlace)
            {
                undo.ConfigFile = Path.Combine(dir, config.File.Replace('/', Path.DirectorySeparatorChar));
                undo.ConfigBackup = backup;
            }
            // neither written nor put back: nothing may go on, Rollback tries again and keeps the original
            if (err != null) throw new Exception(I18n.T("project.own.patchFailed", config.File, err));
            res.PatchedFile = config.File;
            res.BackupFile = backup;
            lines.Add(I18n.T("project.own.patched", config.File, backup));
        }

        // WP-CLI gets this as an argument: nothing that could end it or start an option
        static readonly Regex SiteAddress = new Regex(@"\Ahttps?://[\p{L}\p{M}0-9._~:/%\[\]-]+\z", RegexOptions.IgnoreCase);

        static async Task<bool> ReplaceAddress(ProjectConfig config, string dir, Result res, Undo undo, CancellationToken ct)
        {
            var wpDir = dir;
            var i = config.File.LastIndexOf('/');
            if (i > 0) wpDir = Path.Combine(dir, config.File.Substring(0, i));
            try
            {
                // search-replace writes: only when WordPress really uses the new local database, never a server elsewhere
                var s = Settings.Current;
                if (!config.Matches(dir, res.DbName, "root", s.MysqlRootPassword, s.MysqlPort)) throw new Exception(I18n.T("project.own.wpOtherDb", config.File));
                var host = await Value(wpDir, "config get DB_HOST", ct);
                var name = await Value(wpDir, "config get DB_NAME", ct);
                if (name != res.DbName || host != "127.0.0.1" && host != "127.0.0.1:" + s.MysqlPort && !(OS.IsWindows && (host == "localhost" || host == "localhost:" + s.MysqlPort)))
                    throw new Exception(I18n.T("project.own.wpOtherDb", config.File));

                var old = (await Value(wpDir, "option get home --skip-plugins --skip-themes", ct)).TrimEnd('/');
                if (!SiteAddress.IsMatch(old)) throw new Exception(old == "" ? "siteurl" : old);
                var url = res.Url.TrimEnd('/');

                var plugins = Path.Combine(wpDir, "wp-content", "mu-plugins", "portly-local-ca.php");
                if (Directory.Exists(Path.Combine(wpDir, "wp-content")))
                {
                    if (!File.Exists(plugins)) undo.CaPlugin = plugins;
                    ProjectCreator.WriteWordPressCaPlugin(wpDir);
                }
                if (old == url) return true;
                await Value(wpDir, "search-replace " + Deploy.Arg(old) + " " + Deploy.Arg(url) + " --all-tables --skip-plugins --skip-themes --report-changed-only", ct);
                res.Notes.Add(I18n.T("project.own.wpUrlDone", old, url));
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Warn("WP-CLI: " + ex.Message);
                res.Notes.Add(I18n.T("project.own.wpUrlFailed", ex.Message));
                return false;
            }
        }

        /// <summary>The last line WP-CLI printed; throws when it failed.</summary>
        static async Task<string> Value(string dir, string args, CancellationToken ct)
        {
            var r = await Wp(dir, args, line => { }, ct);
            ct.ThrowIfCancellationRequested();
            var last = (r.Output ?? "").Split('\n').Select(l => l.Trim()).LastOrDefault(l => l != "") ?? "";
            if (!r.Ok) throw new Exception(last.Length > 300 ? last.Substring(0, 300) : last);
            return last;
        }

        // ------------------------------------------------------------------ hints

        static void Hints(ProjectConfig config, string dir, string web, Result res, string name, bool addressChanged)
        {
            var places = new List<string> { dir };
            foreach (var sub in new[] { web, "public", "public_html" })
                if (!string.IsNullOrEmpty(sub) && Directory.Exists(Path.Combine(dir, sub))) places.Add(Path.Combine(dir, sub));

            bool hostRule = false, phpValue = false, rewrite = false;
            foreach (var place in places.Distinct(PathRules.Comparer))
            {
                string[] lines;
                try
                {
                    var f = new FileInfo(Path.Combine(place, ".htaccess"));
                    if (!f.Exists || f.Length > 512 * 1024) continue;
                    lines = File.ReadAllLines(f.FullName);
                }
                catch { continue; }
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].Trim();
                    if (line.StartsWith("#")) continue;
                    rewrite |= line.StartsWith("RewriteRule", StringComparison.OrdinalIgnoreCase);
                    if (!phpValue && Regex.IsMatch(line, @"^php_(admin_)?(value|flag)\b", RegexOptions.IgnoreCase))
                    {
                        phpValue = true;
                        res.Notes.Add(I18n.T("project.own.notePhpValue", i + 1));
                    }
                    var domain = ForcedHost(line);
                    if (!hostRule && domain != null)
                    {
                        hostRule = true;
                        res.Notes.Add(I18n.T("project.own.noteHost", i + 1, domain));
                    }
                }
            }
            var server = Settings.Current.WebServer;
            if (rewrite && server != "apache") res.Notes.Add(I18n.T("project.own.noteRewrite", server));

            if (File.Exists(Path.Combine(dir, "bootstrap", "cache", "config.php"))) res.Notes.Add(I18n.T("project.own.noteLaravelCache"));

            var wpFixed = false;
            if (config.Kind == "wordpress")
            {
                try
                {
                    var text = File.ReadAllText(Path.Combine(dir, config.File.Replace('/', Path.DirectorySeparatorChar)));
                    wpFixed = Regex.IsMatch(text, @"^[ \t]*define\s*\(\s*['""](WP_HOME|WP_SITEURL|DOMAIN_CURRENT_SITE)['""]", RegexOptions.Multiline);
                }
                catch { }
            }
            if (!Sites.IsDomainName(name) && (wpFixed || res.Sql != null && !addressChanged)) res.Notes.Add(I18n.T("project.own.noteUrl"));
            if (config.Kind == "other" || res.Sql != null && config.Kind == "") res.Notes.Add(I18n.T("project.own.notePhp"));
        }

        /// <summary>The domain a .htaccess line forces visitors to, or null.</summary>
        static string ForcedHost(string line)
        {
            var m = Regex.Match(line, @"^RewriteCond\s+%\{HTTP_HOST\}\s+(\S+)", RegexOptions.IgnoreCase);
            if (!m.Success) m = Regex.Match(line, @"^(?:RewriteRule|Redirect(?:Match|Permanent|Temp)?)\s+.*?https?://([^/\s\[\]]+)", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            var host = m.Groups[1].Value.Replace("\\.", ".").Trim('!', '^', '$', '=', '"');
            if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host.Substring(4);
            return Sites.IsDomainName(host) && Sites.IsPublicName(host) ? host : null;
        }

        // ------------------------------------------------------------------ the result

        static string Describe(Options o, Result res, List<string> configLines)
        {
            var sb = new StringBuilder();
            sb.AppendLine(I18n.T("project.own.done", res.SiteName, res.Url));
            if (!o.Source.InPlace) sb.AppendLine(I18n.T("project.own.doneFiles", res.Files.ToString("N0")));
            if (res.Skipped.Count > 0)
            {
                var names = string.Join(", ", res.Skipped.Take(10)) + (res.Skipped.Count > 10 ? " ... (+" + (res.Skipped.Count - 10) + ")" : "");
                sb.AppendLine(I18n.T("project.own.skipped", res.Skipped.Count + " - " + names));
            }
            if (res.DbName != null)
            {
                sb.AppendLine();
                if (res.Sql == null) sb.AppendLine(I18n.T("project.own.dbEmpty", res.DbName));
                else if (res.Sql.Errors > 0) sb.AppendLine(I18n.T("project.own.doneDbErrors", res.DbName, res.Sql.Errors, res.Sql.Message));
                else sb.AppendLine(I18n.T("project.own.doneDb", res.DbName));
                sb.AppendLine();
                sb.AppendLine(I18n.T("project.own.details"));
                sb.AppendLine("  " + I18n.T("project.own.server") + ": 127.0.0.1");
                sb.AppendLine("  " + I18n.T("project.own.port") + ": " + Settings.Current.MysqlPort);
                sb.AppendLine("  " + I18n.T("project.own.db") + ": " + res.DbName);
                sb.AppendLine("  " + I18n.T("project.own.user") + ": root");
                sb.AppendLine("  " + I18n.T("project.own.password") + ": " + I18n.T(Settings.Current.MysqlRootPassword == "" ? "project.own.noPassword" : "project.own.rootPassword"));
            }
            if (configLines.Count + res.Notes.Count > 0) sb.AppendLine();
            foreach (var l in configLines.Concat(res.Notes)) sb.AppendLine(l);
            return sb.ToString().TrimEnd();
        }

        // ------------------------------------------------------------------ files

        static void Extract(Source src, string dest, Result res, ProgressHandler progress, CancellationToken ct)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long shown = -1000;
            SafeZip.Extract(src.Path, src.ContentRoot, dest, res.Skipped, bytes =>
            {
                if (clock.ElapsedMilliseconds - shown < 100 && bytes < src.Bytes) return;
                shown = clock.ElapsedMilliseconds;
                progress(I18n.T("project.own.copying", Units.Bytes(bytes), Units.Bytes(src.Bytes)), bytes, src.Bytes);
            }, ct);
            Walk(dest, ct, null, (f, rel) => res.Files++, rel => { });
        }

        static void Copy(Source src, string dest, Result res, ProgressHandler progress, CancellationToken ct)
        {
            var from = src.ContentRoot == "" ? src.Path : Path.Combine(src.Path, src.ContentRoot.Replace('/', Path.DirectorySeparatorChar));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long shown = -1000, total = 0;
            var buffer = new byte[1 << 20];
            Action report = () =>
            {
                if (clock.ElapsedMilliseconds - shown < 100) return;
                shown = clock.ElapsedMilliseconds;
                var all = Math.Max(src.Bytes, total);
                progress(I18n.T("project.own.copying", Units.Bytes(total), Units.Bytes(all)), total, all);
            };
            Walk(from, ct,
                (folder, rel) =>
                {
                    var to = Path.Combine(dest, rel.Replace('/', Path.DirectorySeparatorChar));
                    try
                    {
                        Directory.CreateDirectory(to);
                        if (OS.IsWindows && (folder.Attributes & FileAttributes.Hidden) != 0) File.SetAttributes(to, File.GetAttributes(to) | FileAttributes.Hidden);
                    }
                    catch (PathTooLongException) { res.Skipped.Add(rel + "/"); }
                },
                (file, rel) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (CopyFile(file, Path.Combine(dest, rel.Replace('/', Path.DirectorySeparatorChar)), buffer, ref total, report, ct)) res.Files++;
                    else res.Skipped.Add(rel);
                },
                res.Skipped.Add);
        }

        /// <summary>
        /// False: the source cannot be read (locked, no rights) or the name cannot be used here. A failure to write (disk
        /// full) is thrown.
        /// </summary>
        static bool CopyFile(FileInfo file, string to, byte[] buffer, ref long total, Action report, CancellationToken ct)
        {
            FileStream input = null;
            // macOS / Linux: an empty file is not opened, a pipe or socket would never return. (Windows always opens: the size a
            // folder listing gives can lag behind for a file another program is writing.)
            bool open = OS.IsWindows || file.Length > 0;
            for (int attempt = 0; open && input == null; attempt++)
            {
                try { input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16); }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    if (attempt >= 1) return false;
                    Thread.Sleep(300);
                }
            }
            bool complete = false, created = false;
            try
            {
                FileStream output = null;
                for (int attempt = 0; output == null; attempt++)
                {
                    try { output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16); }
                    catch (PathTooLongException) { return false; }
                    catch (DirectoryNotFoundException) { return false; }
                    catch (Exception ex)
                    {
                        if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                        // two names this system treats as one: the first stays
                        if (File.Exists(to) || Directory.Exists(to)) return false;
                        if (attempt >= 4) throw;
                        Thread.Sleep(300);
                    }
                }
                created = true;
                using (output)
                {
                    while (input != null)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n;
                        try { n = input.Read(buffer, 0, buffer.Length); }
                        catch (IOException) { return false; }   // a locked region
                        if (n <= 0) break;
                        output.Write(buffer, 0, n);
                        total += n;
                        report();
                    }
                }
                complete = true;
            }
            finally
            {
                if (input != null) input.Dispose();
                if (created && !complete) try { File.Delete(to); } catch { }
            }
            try
            {
#if !NETFRAMEWORK
                if (!OS.IsWindows) File.SetUnixFileMode(to, File.GetUnixFileMode(file.FullName));
#endif
                File.SetLastWriteTimeUtc(to, file.LastWriteTimeUtc);
                var keep = file.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden);
                if (OS.IsWindows && keep != 0) File.SetAttributes(to, File.GetAttributes(to) | keep);
            }
            catch (Exception ex) { Log.Warn(to + ": " + ex.Message); }
            return true;
        }

        /// <summary>One rename, retried while something (an antivirus) holds a file. Never file by file into a served folder.</summary>
        static void Publish(string from, string to)
        {
            if (Directory.Exists(to) && !PathRules.Same(from, to) || File.Exists(to))
                throw new Exception(I18n.T("err.projectExists", Path.GetFileName(to)));
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // the finished project is a normal folder; a hidden one would never be listed
                    bool hide = Path.GetFileName(to).StartsWith(StagingPrefix, StringComparison.Ordinal);
                    if (OS.IsWindows && !hide) File.SetAttributes(from, File.GetAttributes(from) & ~FileAttributes.Hidden);
                    Directory.Move(from, to);
                    if (OS.IsWindows && hide) File.SetAttributes(to, File.GetAttributes(to) | FileAttributes.Hidden);
                    return;
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    if (attempt >= 9 || Directory.Exists(to)) throw;
                    Thread.Sleep(500);
                }
            }
        }

        static void Register(string siteName, bool sub, string webRoot, bool looksLikeProject, bool isNew)
        {
            var ini = new Ini(Paths.SitesFile);
            bool changed = false;
            // left over from a deleted project of the same name (disabled, another PHP version ...)
            if (isNew && ini.Section(siteName).Count > 0) { ini.RemoveSection(siteName); changed = true; }
            if (sub) { ini.Set(siteName, "sub", "1"); changed = true; }
            // "root=" (also empty) makes a folder without the usual files show up
            if ((!string.IsNullOrEmpty(webRoot) || !looksLikeProject && !sub) && ini.Get(siteName, "root", "") == ""
                && (isNew || !Sites.ScanAll().Any(s => s.Name == siteName) || !string.IsNullOrEmpty(webRoot)))
            {
                ini.Set(siteName, "root", (webRoot ?? "").Replace('/', Path.DirectorySeparatorChar));
                changed = true;
            }
            if (changed) ini.Save();
        }

        /// <summary>Takes everything back. A translated message when the settings file could not be put back, else null.</summary>
        static string Rollback(Undo undo)
        {
            string left = null;
            Action<Action> attempt = a => { try { a(); } catch (Exception ex) { Log.Warn(ex.Message); } };
            if (undo.ConfigFile != null)
            {
                try
                {
                    var original = File.ReadAllBytes(undo.ConfigBackup);
                    if (!ProjectConfig.HasContent(undo.ConfigFile, original)) ProjectConfig.SafeWrite(undo.ConfigFile, original);
                }
                catch (Exception ex)
                {
                    left = I18n.T("project.own.restoreFailed", undo.ConfigFile, undo.ConfigBackup);
                    Log.Warn(left + " " + ex.Message);
                    undo.BackupDir = null;   // the only copy of the original stays
                }
            }
            if (undo.CaPlugin != null) attempt(() => File.Delete(undo.CaPlugin));
            if (undo.Database != null)
                attempt(() =>
                {
                    var err = Db.Drop(undo.Database);
                    if (err != null) Log.Warn(err);
                });
            // only now: with the database gone nothing needs the account as its definer, so it is dropped and not locked
            // (it is also the account a good import already locked, when something failed after it)
            if (undo.ImportUser != null) DropImportUser(undo.ImportUser);
            if (undo.Staging != null) DeleteTree(undo.Staging);
            if (undo.Temp != null) DeleteTree(undo.Temp);
            if (undo.BackupDir != null)
                attempt(() =>
                {
                    DeleteTree(undo.BackupDir);
                    var parent = Path.GetDirectoryName(undo.BackupDir);
                    if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
                });
            return left;
        }

        /// <summary>Deletes a folder this class made; links are removed, never followed. Retries for antivirus locks.</summary>
        static void DeleteTree(string dir)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    var info = new DirectoryInfo(dir);
                    if (!info.Exists) return;
                    DeleteContents(info);
                    info.Delete();
                    return;
                }
                catch (Exception ex)
                {
                    if (attempt == 9) Log.Warn(dir + ": " + ex.Message);
                    Thread.Sleep(300);
                }
            }
        }

        static void DeleteContents(DirectoryInfo dir)
        {
            if (IsLink(dir)) return;
            foreach (var e in dir.GetFileSystemInfos())
            {
                var sub = e as DirectoryInfo;
                if (sub != null) DeleteContents(sub);
                else if ((e.Attributes & FileAttributes.ReadOnly) != 0 && !IsLink(e)) e.Attributes &= ~FileAttributes.ReadOnly;
                e.Delete();
            }
        }

        /// <summary>At start: remove staging folders and import users a crashed Portly left behind. Never throws.</summary>
        public static void CleanStale()
        {
            try
            {
                var old = DateTime.UtcNow.AddDays(-1);
                var found = new List<DirectoryInfo>();
                var root = new DirectoryInfo(Settings.Current.DocumentRoot);
                if (root.Exists) found.AddRange(root.GetDirectories(StagingPrefix + "*").Where(d => StagingName.IsMatch(d.Name)));
                var tmp = new DirectoryInfo(Paths.Tmp);
                if (tmp.Exists) found.AddRange(tmp.GetDirectories(TempPrefix + "*"));
                foreach (var d in found)
                    if (d.CreationTimeUtc < old && d.LastWriteTimeUtc < old) DeleteTree(d.FullName);
            }
            catch (Exception ex) { Log.Warn(ex.Message); }
            try { if (Db.Running) Db.DropStaleImportUsers(); }
            catch (Exception ex) { Log.Warn(ex.Message); }
        }
    }
}
