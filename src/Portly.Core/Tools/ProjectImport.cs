using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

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

        public static Source Inspect(string path, CancellationToken ct) { throw new NotImplementedException(); }

        /// <summary>Project name from a folder / zip path: "C:\x\Benim Sitem\public_html" -> "benim-sitem".</summary>
        public static string SuggestName(string path) { throw new NotImplementedException(); }

        /// <summary>wanted, or the first free wanted_2, wanted_3 ... (names compared without case, at most 64 characters).</summary>
        public static string FreeDbName(string wanted, ICollection<string> existing) { throw new NotImplementedException(); }

        /// <summary>Everything that can be checked before the start; a translated message, or null. Asks the server when CreateDb.</summary>
        public static string Validate(Options o) { throw new NotImplementedException(); }

        /// <summary>
        /// Throws OperationCanceledException after a cancel and Exception (translated message) on failure; both leave no project
        /// folder, no new database and no sites.ini entry behind.
        /// </summary>
        public static Task<Result> RunAsync(Options o, ProgressHandler progress, CancellationToken ct) { throw new NotImplementedException(); }

        /// <summary>At start: remove staging folders and import users a crashed Portly left behind. Never throws.</summary>
        public static void CleanStale() { }
    }
}
