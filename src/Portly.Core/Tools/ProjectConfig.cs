using System;

namespace Portly.Tools
{
    /// <summary>
    /// The database settings a finished project carries in its own files. wp-config.php and .env can be rewritten; every other
    /// format is only pointed at. The password is read to compare it, never kept, logged or shown.
    /// </summary>
    public class ProjectConfig
    {
        /// <summary>"wordpress", "env", "other" or "" (nothing found).</summary>
        public string Kind = "";
        /// <summary>Path below the project folder, with '/'.</summary>
        public string File = "";
        /// <summary>Line of the database name (1-based), 0 = unknown.</summary>
        public int Line;
        /// <summary>"MySQL", "PostgreSQL", "SQLite", "SQL Server", "MongoDB" or "".</summary>
        public string Engine = "";
        public string DbName = "", DbUser = "", DbHost = "";
        /// <summary>wp-config.php / .env in a form where every value can be replaced safely.</summary>
        public bool CanPatch;

        /// <param name="dir">Project folder.</param>
        public static ProjectConfig Detect(string dir) { throw new NotImplementedException(); }

        /// <summary>The project's own settings already are these (then nothing has to be changed).</summary>
        public bool Matches(string dir, string db, string user, string password, int port) { throw new NotImplementedException(); }

        /// <summary>
        /// Writes the values (and APP_URL in a .env when url is not null), after saving the original in backupDir.
        /// Returns null, or the error text; after an error the file is as it was.
        /// </summary>
        public string Patch(string dir, string db, string user, string password, int port, string url, string backupDir, out string backupFile) { throw new NotImplementedException(); }
    }
}
