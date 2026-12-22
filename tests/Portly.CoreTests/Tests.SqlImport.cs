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
    /// <summary>
    /// SQL import for dumps of unknown origin: the filter, character sets and file kinds (no server needed), and the whole
    /// import against real MariaDB and MySQL servers on ports 13411 / 13412 (skipped when the package is not installed).
    /// </summary>
    static partial class Program
    {
        const string Turkish = "ğşıİöü ĞŞÖÜç";

        static void Suite_SqlImport()
        {
            Paths.EnsureAll();
            SqlFilterKeepsData();
            SqlFilterDatabases();
            SqlFilterCompatibility();
            SqlFileKinds();
            SqlCharsets();
        }

        // ------------------------------------------------------------------ helpers

        static string Filtered(DumpFilter f, params string[] lines) { return string.Join("\n", lines.Select(f.Apply)); }

        static DumpFilter SingleDb() { return new DumpFilter(false, new Version(8, 4), true); }

        static string SqlFile(string name, string text, Encoding enc = null)
        {
            var file = Path.Combine(Paths.Tmp, "sqlimp-" + name);
            enc = enc ?? new UTF8Encoding(false);
            using (var fs = File.Create(file))
            {
                var bom = enc.GetPreamble();
                fs.Write(bom, 0, bom.Length);
                var bytes = enc.GetBytes(text);
                fs.Write(bytes, 0, bytes.Length);
            }
            return file;
        }

        /// <summary>Windows-1254 bytes for the Turkish letters (no code page provider needed).</summary>
        static byte[] Cp1254(string text)
        {
            var bytes = Encoding.GetEncoding(28591).GetBytes(text.Replace('Ğ', 'Ð').Replace('İ', 'Ý').Replace('Ş', 'Þ').Replace('ğ', 'ð').Replace('ı', 'ý').Replace('ş', 'þ'));
            return bytes;
        }

        static string BytesFile(string name, byte[] bytes)
        {
            var file = Path.Combine(Paths.Tmp, "sqlimp-" + name);
            File.WriteAllBytes(file, bytes);
            return file;
        }

        // ------------------------------------------------------------------ filter

        static void SqlFilterKeepsData()
        {
            // everything that looks like SQL inside strings, identifiers and comments must come out as it went in
            var data = new[]
            {
                "INSERT INTO `posts` VALUES (1,'USE other; DROP DATABASE x;',\"DEFINER=`a`@`b` utf8mb4_0900_ai_ci\"),",
                "(2,'it\\'s -- not a comment','a''b'';USE other;','back\\\\'),",
                "(3,'first line",
                "USE other;",
                "DROP DATABASE other;",
                "source /etc/passwd",
                "\\! calc",
                "/*M!999999 */ SET @@SESSION.SQL_LOG_BIN=0;",
                "CREATE DEFINER=`root`@`localhost` VIEW `olddb`.`v` COLLATE utf8mb4_uca1400_ai_ci",
                "last ');",
                "-- USE other; it's a comment",
                "# DROP DATABASE other; \"",
                "/* it's",
                "USE other;",
                "*/ SELECT 1;",
                "CREATE TABLE `a'b` (`utf8mb4_0900_ai_ci` int COMMENT 'utf8mb4_0900_ai_ci DEFINER=`x`');",
                "UPDATE `t` SET `definer`='DEFINER=`x`@`y`' WHERE 1;",
            };
            foreach (var single in new[] { false, true })
            {
                var f = new DumpFilter(true, new Version(11, 8), single);
                var changed = data.Where(l => f.Apply(l) != l).ToList();
                Check("sql filter: data untouched (single database " + single + ")", changed.Count == 0 && !f.Abort, string.Join(" | ", changed));
            }
            var g = SingleDb();
            Check("sql filter: statement after a multi-line string is still seen",
                Filtered(g, "INSERT INTO t VALUES ('a", "b'); USE `one`;", "SELECT 1;") == "INSERT INTO t VALUES ('a\nb'); \nSELECT 1;", "");
        }

        static void SqlFilterDatabases()
        {
            var f = SingleDb();
            var res = Filtered(f,
                "/*!40000 DROP DATABASE IF EXISTS `shop`*/;",
                "CREATE DATABASE /*!32312 IF NOT EXISTS*/ `shop` /*!40100 DEFAULT CHARACTER SET utf8mb4 */ /*!80016 DEFAULT ENCRYPTION='N' */;",
                "",
                "USE `shop`;",
                "DROP DATABASE other;",
                "DROP SCHEMA IF EXISTS `other`; DROP TABLE IF EXISTS `x`;",
                "ALTER DATABASE `shop` CHARACTER SET latin1 ;",
                "use shop",
                "use `SHOP`;");
            Check("sql filter: database statements removed, line count kept", res == "\n\n\n\n\n DROP TABLE IF EXISTS `x`;\n\n\n" && !f.Abort, res.Replace("\n", "\\n"));
            Check("sql filter: the one database is known", f.Databases.Count == 1 && f.Databases[0] == "shop", string.Join(",", f.Databases));
            Check("sql filter: a second database aborts", f.Apply("USE mysql;") == "" && f.Abort && f.Databases.SequenceEqual(new[] { "shop", "mysql" }) && f.Apply("SELECT 1;") == "");

            f = SingleDb();
            Check("sql filter: CREATE DATABASE of another name aborts", f.Apply("CREATE DATABASE a;") == "" && !f.Abort && f.Apply("CREATE SCHEMA IF NOT EXISTS `b`;") == "" && f.Abort);
            f = SingleDb();
            Check("sql filter: second database behind another statement on one line", f.Apply("USE a; SELECT 1; /*!40000 USE b */;") == "" && f.Abort);
            f = SingleDb();
            f.Apply("USE `old`;");
            var q = Filtered(f,
                "CREATE TABLE IF NOT EXISTS `old`.`t` (`id` int, FOREIGN KEY (`id`) REFERENCES `old`.`p` (`id`));",
                "INSERT INTO `old`.`t` VALUES ('`old`.`t`');",
                "INSERT IGNORE INTO `OLD`.`t` (`a`) VALUES (1);",
                "LOCK TABLES `old`.`t` WRITE;",
                "SELECT `old`.`t`.`id` FROM `old`.`t` JOIN `p` ON `old`.`id` = `p`.`id`;",
                "CREATE TRIGGER tr BEFORE INSERT ON `old`.`t` FOR EACH ROW SET @x=1;",
                "INSERT INTO `elsewhere`.`t` VALUES (1);");
            var want = "CREATE TABLE IF NOT EXISTS `t` (`id` int, FOREIGN KEY (`id`) REFERENCES `p` (`id`));\n" +
                       "INSERT INTO `t` VALUES ('`old`.`t`');\n" +
                       "INSERT IGNORE INTO `t` (`a`) VALUES (1);\n" +
                       "LOCK TABLES `t` WRITE;\n" +
                       "SELECT `t`.`id` FROM `t` JOIN `p` ON `old`.`id` = `p`.`id`;\n" +
                       "CREATE TRIGGER tr BEFORE INSERT ON `t` FOR EACH ROW SET @x=1;\n" +
                       "INSERT INTO `elsewhere`.`t` VALUES (1);";
            Check("sql filter: the old database name taken off object names only", q == want, q.Replace("\n", "\\n"));

            var all = new DumpFilter(false, new Version(8, 4));
            Check("sql filter: whole-server import keeps USE and DEFINER",
                all.Apply("USE `a`; USE `b`;") == "USE `a`; USE `b`;" && all.Apply("CREATE DEFINER=`u`@`%` VIEW v AS SELECT 1;").Contains("DEFINER=`u`@`%`") && !all.Abort);

            f = SingleDb();
            var def = Filtered(f,
                "CREATE DEFINER=`root`@`localhost` PROCEDURE `p`() SELECT 1;",
                "/*!50003 CREATE*/ /*!50017 DEFINER=`a b`@`%`*/ /*!50003 TRIGGER `tr` BEFORE INSERT ON `t` FOR EACH ROW SET @x=1 */;",
                "/*!50001 CREATE ALGORITHM=UNDEFINED */",
                "/*!50013 DEFINER=`root`@`localhost` SQL SECURITY DEFINER */",
                "/*!50001 VIEW `v` AS select 1 AS `1` */;",
                "CREATE definer = 'x'@'y' FUNCTION f() RETURNS int RETURN 1;",
                "CREATE DEFINER=CURRENT_USER() EVENT e ON SCHEDULE EVERY 1 DAY DO SELECT 1;",
                "ALTER DEFINER=root@localhost VIEW v AS SELECT 2;");
            Check("sql filter: DEFINER removed", def.IndexOf("DEFINER=", StringComparison.OrdinalIgnoreCase) < 0 && def.IndexOf("definer =", StringComparison.Ordinal) < 0 &&
                def.Contains("SQL SECURITY DEFINER") && def.Contains("/*!50017 */") && def.Contains("CREATE  PROCEDURE `p`() SELECT 1;") && def.Split('\n').Length == 8, def.Replace("\n", "\\n"));

            all = new DumpFilter(false, new Version(8, 4));
            const string imp = "`portly_imp_0123456789abcdef`@`localhost`";
            Check("sql filter: definer of a throw-away account removed in whole dumps, but not from events",
                all.Apply("CREATE DEFINER=" + imp + " TRIGGER t1 BEFORE INSERT ON t FOR EACH ROW SET @x=1;") == "CREATE  TRIGGER t1 BEFORE INSERT ON t FOR EACH ROW SET @x=1;" &&
                all.Apply("/*!50106 CREATE*/ /*!50117 DEFINER=" + imp + "*/ /*!50106 EVENT `e` ON SCHEDULE EVERY 1 DAY DO SELECT 1 */ ;").Contains(imp) &&
                all.Apply("CREATE DEFINER=`portly_imp_custom`@`%` VIEW v AS SELECT 1;").Contains("portly_imp_custom"));

            var body = new[] { "DELIMITER ;;", "CREATE DEFINER=`a`@`b` TRIGGER t1 BEFORE UPDATE ON t FOR EACH ROW BEGIN", "IF definer = user THEN SET @x=1; END IF;", "END;;" };
            var kept = Filtered(SingleDb(), body);
            Check("sql filter: a column called definer inside a trigger stays", kept.Contains("IF definer = user THEN") && !kept.Contains("`a`@`b`"), kept.Replace("\n", "\\n"));

            f = SingleDb();
            var delim = Filtered(f,
                "USE a;",
                "DELIMITER $$",
                "CREATE TRIGGER x BEFORE INSERT ON t FOR EACH ROW BEGIN",
                "  SET @a = 1; SET @b = '$$';",
                "END$$",
                "USE b$$");
            Check("sql filter: DELIMITER followed", f.Abort && delim.Contains("END$$") && delim.Contains("SET @a = 1; SET @b = '$$';"), delim.Replace("\n", "\\n"));
        }

        static void SqlFilterCompatibility()
        {
            var toMysql = new DumpFilter(false, new Version(8, 4));
            var toMaria = new DumpFilter(true, new Version(11, 8));
            var oldMaria = new DumpFilter(true, new Version(10, 6));
            Check("sql filter: unknown 0900 names for MariaDB",
                toMaria.Apply("a varchar(9) COLLATE utf8mb4_de_pb_0900_ai_ci, b char(1) COLLATE utf8mb4_ja_0900_as_cs_ks, c char(1) COLLATE utf8mb4_tr_0900_ai_ci) COLLATE=utf8mb4_sv_0900_as_cs;") ==
                "a varchar(9) COLLATE utf8mb4_unicode_ci, b char(1) COLLATE utf8mb4_unicode_ci, c char(1) COLLATE utf8mb4_turkish_ci) COLLATE=utf8mb4_bin;");
            Check("sql filter: unknown uca1400 names for MySQL",
                toMysql.Apply("COLLATE uca1400_ai_ci, COLLATE utf8mb4_uca1400_swedish_as_ci, COLLATE utf8mb3_uca1400_nopad_as_cs, COLLATE=utf32_uca1400_ai_ci;") ==
                "COLLATE utf8mb4_unicode_ci, COLLATE utf8mb4_unicode_ci, COLLATE utf8mb3_bin, COLLATE=utf32_unicode_ci;");
            Check("sql filter: uca1400 kept for a new MariaDB, replaced for an old one",
                toMaria.Apply("COLLATE=utf8mb4_uca1400_ai_ci;") == "COLLATE=utf8mb4_uca1400_ai_ci;" && oldMaria.Apply("COLLATE=utf8mb4_uca1400_ai_ci;") == "COLLATE=utf8mb4_unicode_ci;");
            Check("sql filter: collation in a SET value", toMaria.Apply("SET collation_connection = 'utf8mb4_0900_ai_ci';") == "SET collation_connection = 'utf8mb4_unicode_ci';");
            var quoted = new DumpFilter(false, new Version(8, 4));
            Check("sql filter: quoted collation in definitions and ALTER",
                quoted.Apply("CREATE TABLE u (a varchar(9) COLLATE \"utf8mb4_uca1400_ai_ci\", b text CHARACTER SET 'utf8mb4' COLLATE 'uca1400_ai_ci') COLLATE='utf8mb4_uca1400_ai_ci';") ==
                "CREATE TABLE u (a varchar(9) COLLATE \"utf8mb4_unicode_ci\", b text CHARACTER SET 'utf8mb4' COLLATE 'utf8mb4_unicode_ci') COLLATE='utf8mb4_unicode_ci';" &&
                Filtered(quoted, "ALTER TABLE u CONVERT TO CHARACTER SET utf8mb4 COLLATE", "  = 'utf8mb4_uca1400_turkish_ai_ci';", "ALTER DATABASE d DEFAULT COLLATE = /*!100000 */ 'utf8mb4_uca1400_ai_ci';") ==
                "ALTER TABLE u CONVERT TO CHARACTER SET utf8mb4 COLLATE\n  = 'utf8mb4_turkish_ci';\nALTER DATABASE d DEFAULT COLLATE = /*!100000 */ 'utf8mb4_unicode_ci';" &&
                new DumpFilter(true, new Version(10, 6)).Apply("CREATE TABLE u (a int) COLLATE = 'utf8mb4_0900_ai_ci';") == "CREATE TABLE u (a int) COLLATE = 'utf8mb4_unicode_ci';");
            var values = new[]
            {
                "CREATE TABLE u (`charset` varchar(40) DEFAULT 'utf8mb4_uca1400_ai_ci' COMMENT 'COLLATE=utf8mb4_uca1400_ai_ci', b enum('utf8mb4_0900_ai_ci','x') COMMENT \"CHARSET 'utf8mb4_0900_ai_ci'\") COMMENT='utf8mb4_uca1400_ai_ci';",
                "INSERT INTO u VALUES ('COLLATE=\\'utf8mb4_uca1400_ai_ci\\'', 'utf8mb4_uca1400_ai_ci');",
                "UPDATE u SET charset='utf8mb4_uca1400_ai_ci' WHERE charset = 'utf8mb4_0900_ai_ci';",
                "DELIMITER ;;",
                "CREATE PROCEDURE p() BEGIN SELECT * FROM u WHERE charset = 'utf8mb4_uca1400_ai_ci'; END;;",
            };
            var plain = new DumpFilter(false, new Version(8, 4));
            var touched = values.Where(l => plain.Apply(l) != l).ToList();
            Check("sql filter: quoted collation names that are data stay", touched.Count == 0, string.Join(" | ", touched));
            Check("sql filter: names that only look like collations stay", toMaria.Apply("SELECT sales_0900_total, x_uca1400 FROM t;") == "SELECT sales_0900_total, x_uca1400 FROM t;");
            Check("sql filter: NO_AUTO_CREATE_USER removed for MySQL 8 only",
                toMysql.Apply("/*!50003 SET sql_mode = 'STRICT_TRANS_TABLES,NO_AUTO_CREATE_USER,NO_ENGINE_SUBSTITUTION' */ ;") == "/*!50003 SET sql_mode = 'STRICT_TRANS_TABLES,NO_ENGINE_SUBSTITUTION' */ ;" &&
                toMysql.Apply("SET SQL_MODE='NO_AUTO_CREATE_USER';") == "SET SQL_MODE='';" &&
                toMaria.Apply("SET SQL_MODE='NO_AUTO_CREATE_USER';") == "SET SQL_MODE='NO_AUTO_CREATE_USER';");
            Check("sql filter: binary log and GTID statements dropped",
                toMysql.Apply("SET @@SESSION.SQL_LOG_BIN= 0;") == "" && toMysql.Apply("SET @MYSQLDUMP_TEMP_LOG_BIN = @@SESSION.SQL_LOG_BIN;") != "" &&
                toMysql.Apply("SET @@SESSION.SQL_LOG_BIN = @MYSQLDUMP_TEMP_LOG_BIN;") == "" && toMysql.Apply("SET @@GLOBAL.GTID_PURGED=/*!80000 '+'*/ 'a:1-5,") == "" &&
                toMysql.Apply("b:1-3';") == "" && toMysql.Apply("SELECT 1;") == "SELECT 1;");
            Check("sql filter: use without a delimiter becomes a statement", toMysql.Apply("use shop\r") == "use shop;\r" && toMysql.Apply("USE `a`;") == "USE `a`;" && toMysql.Apply("SELECT 1;") == "SELECT 1;");
            Check("sql filter: comment with DEFAULT ENCRYPTION removed for MariaDB",
                new DumpFilter(true, new Version(11, 8)).Apply("CREATE DATABASE `x` /*!40100 DEFAULT CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci */ /*!80016 DEFAULT ENCRYPTION='N' */;") ==
                "CREATE DATABASE `x` /*!40100 DEFAULT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci */ ;");
            Check("sql filter: sandbox header dropped", toMysql.Apply("/*M!999999\\- enable the sandbox mode */ ") == "");
            Check("sql filter: CR at the line end kept", toMaria.Apply("SELECT 1;\r") == "SELECT 1;\r");
        }

        // ------------------------------------------------------------------ file kinds and character sets

        static void SqlFileKinds()
        {
            Func<string, string, string> kind = (name, text) => SqlImport.ForeignKind(SqlFile(name, text));
            var mysql = new Dictionary<string, string>
            {
                { "mysqldump", "-- MySQL dump 10.13  Distrib 8.4.11\n/*!40101 SET NAMES utf8mb4 */;\nCREATE TABLE `t` (\n  `id` int NOT NULL AUTO_INCREMENT\n) ENGINE=InnoDB;\n" },
                { "mariadb-dump", "/*M!999999\\- enable the sandbox mode */ \n-- MariaDB dump 10.19\n/*M!100616 SET NOTE_VERBOSITY=0 */;\n" },
                { "phpmyadmin", "-- phpMyAdmin SQL Dump\nSET SQL_MODE = \"NO_AUTO_VALUE_ON_ZERO\";\nSTART TRANSACTION;\nCREATE TABLE `t` (`id` int(11) NOT NULL) ENGINE=MyISAM;\n" },
                { "heidisql", "-- --------------------------------------------------------\n-- Host: 127.0.0.1\n-- HeidiSQL Version: 12.6\n/*!40101 SET @OLD_CHARACTER_SET_CLIENT=@@CHARACTER_SET_CLIENT */;\n" },
                { "navicat", "/*\n Navicat Premium Data Transfer\n*/\nSET NAMES utf8mb4;\nSET FOREIGN_KEY_CHECKS = 0;\nDROP TABLE IF EXISTS `a`;\n" },
                { "adminer", "-- Adminer 4.8.1 MySQL 8.0.30 dump\nSET NAMES utf8;\nSET time_zone = '+00:00';\nDROP TABLE IF EXISTS `a`;\n" },
                { "quoting", "-- MySQL dump\nINSERT INTO `posts` VALUES (1,'PRAGMA foreign_keys=OFF; SET ANSI_NULLS ON\\nGO');\n" },
                { "plain", "create table a (id int);\ninsert into a values (1);\n" },
                { "plain multi-line", "insert into help values ('run this:\nSET statement_timeout = 0;\nGO\n');\n" },
            };
            var wrong = mysql.Select(p => new { p.Key, Got = kind(p.Key + ".sql", p.Value) }).Where(x => x.Got != null).Select(x => x.Key + "=" + x.Got).ToList();
            Check("sql kind: MySQL tool dumps are accepted", wrong.Count == 0, string.Join(", ", wrong));
            const string pg = "--\n-- PostgreSQL database dump\n--\nSET statement_timeout = 0;\nCREATE TABLE public.users (id integer);\nCOPY public.users (id) FROM stdin;\n";
            const string lite = "PRAGMA foreign_keys=OFF;\nBEGIN TRANSACTION;\nCREATE TABLE `a` (\"id\" INTEGER PRIMARY KEY AUTOINCREMENT);\n";
            const string mssql = "USE [shop]\r\nGO\r\nSET ANSI_NULLS ON\r\nGO\r\nCREATE TABLE [dbo].[a]([id] [int] IDENTITY(1,1) NOT NULL)\r\n";
            Check("sql kind: PostgreSQL", kind("pg.sql", pg) == "PostgreSQL" && kind("pg2.sql", "SET client_encoding = 'UTF8';\nSET standard_conforming_strings = on;\n") == "PostgreSQL");
            Check("sql kind: SQLite", kind("lite.sql", lite) == "SQLite" && kind("lite.db", "SQLite format 3\0\x10\0") == "SQLite");
            Check("sql kind: SQL Server, also as UTF-16", kind("ms.sql", mssql) == "SQL Server" && SqlImport.ForeignKind(SqlFile("ms16.sql", mssql, Encoding.Unicode)) == "SQL Server");
            Check("sql kind: binary file", kind("bin.sql", "PK\u0003\u0004\0\0\0junk") == "?");
            var gz = Path.Combine(Paths.Tmp, "sqlimp-pg.sql.gz");
            using (var g = new GZipStream(File.Create(gz), CompressionMode.Compress)) { var b = Encoding.UTF8.GetBytes(pg); g.Write(b, 0, b.Length); }
            var zip = Path.Combine(Paths.Tmp, "sqlimp-lite.zip");
            File.Delete(zip);
            using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
            using (var w = new StreamWriter(z.CreateEntry("x/dump.sql").Open())) w.Write(lite);
            Check("sql kind: inside .gz and .zip", SqlImport.ForeignKind(gz) == "PostgreSQL" && SqlImport.ForeignKind(zip) == "SQLite");
            Check("sql kind: .tar.gz is not a SQL file", !SqlImport.IsSupported("backup.tar.gz") && SqlImport.IsSupported("a.sql.gz") && SqlImport.IsSupported("a.gz") && SqlImport.IsSupported("A.ZIP"));
        }

        static void SqlCharsets()
        {
            Func<string, byte[], string> charset = (name, bytes) => SqlImport.ConnectionCharset(BytesFile(name, bytes), CancellationToken.None);
            var insert = "INSERT INTO t VALUES ('" + Turkish + "');\n";
            Check("sql charset: valid UTF-8", charset("u8.sql", Encoding.UTF8.GetBytes(insert)) == "utf8mb4" && charset("ascii.sql", Encoding.ASCII.GetBytes("SELECT 1;\n")) == "utf8mb4");
            Check("sql charset: Windows-1254 without SET NAMES", charset("tr.sql", Cp1254(insert)) == "latin5");
            Check("sql charset: Turkish letters far down the file", charset("trfar.sql", Cp1254(new string('-', 200000) + "\n-- café\n" + new string('-', 200000) + "\n" + insert)) == "latin5");
            Check("sql charset: other single-byte text", charset("de.sql", Cp1254("INSERT INTO t VALUES ('Müller café');\n")) == "latin1");
            Check("sql charset: latin1 tables keep the bytes", charset("l1.sql", Cp1254("CREATE TABLE t (a text) DEFAULT CHARSET=latin1;\n" + insert)) == "latin1");
            Check("sql charset: the file's own SET NAMES wins", charset("own.sql", Cp1254("/*!40101 SET NAMES latin1 */;\n" + insert)) == "utf8mb4");
        }

        // ------------------------------------------------------------------ real servers

        static void Suite_SqlImportServer()
        {
            Paths.EnsureAll();
            var s = Settings.Current;
            int oldPort = s.MysqlPort;
            var oldEngine = s.DbEngine;
            var oldPassword = s.MysqlRootPassword;
            var svc = ServiceManager.MySql;
            var engines = new[] { new { Engine = "mariadb", Port = 13411 }, new { Engine = "mysql", Port = 13412 } };
            foreach (var e in engines)
            {
                s.DbEngine = e.Engine;
                if (PackageTypes.ActiveDir(e.Engine) == null) { Console.WriteLine("  SKIP " + e.Engine + ": not installed"); continue; }
                ProvideTemplates();
                s.MysqlPort = e.Port;
                s.MysqlRootPassword = "";
                try
                {
                    svc.StartAsync().GetAwaiter().GetResult();
                    Check(e.Engine + ": server running", svc.State == ServiceState.Running, svc.LastError);
                    if (svc.State != ServiceState.Running) continue;
                    var tag = e.Engine + ": ";
                    Check(tag + "client commands switched off with the client's own option",
                        SqlImport.NoClientCommands() == (e.Engine == "mariadb" ? "--sandbox --binary-mode" : "--skip-commands --binary-mode"), SqlImport.NoClientCommands());
                    Run(tag + "databases and accounts", () => ServerAccounts(tag));
                    Run(tag + "normal dump", () => ServerNormalDump(tag));
                    Run(tag + "character sets", () => ServerCharsets(tag));
                    Run(tag + "hostile dump", () => ServerHostile(tag));
                    Run(tag + "errors and cancel", () => ServerErrorsAndCancel(tag));
                    Run(tag + "rights of every account", () => ServerSharedRights(tag, e.Engine == "mariadb"));
                    Run(tag + "line ends and definitions", () => ServerLineEnds(tag));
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

        static string Query(string sql)
        {
            var r = Database.Sql(sql, 120000);
            return Database.Clean(r).Replace("\r", "");
        }

        static void Exec(string sql)
        {
            var r = Database.Sql(sql, 120000);
            if (!r.Ok) throw new Exception(Database.Clean(r));
        }

        static void Fresh(string db)
        {
            Exec("DROP DATABASE IF EXISTS `" + db + "`;");
            var err = Database.CreateNewDatabase(db);
            if (err != null) throw new Exception(err);
        }

        static string ImportAccounts() { return Query("SELECT CONCAT(User,'@',Host) FROM mysql.user WHERE User LIKE 'portly\\_imp\\_%' ORDER BY 1;"); }

        /// <summary>The way "My own files" imports: throw-away account, one database, account dropped afterwards.</summary>
        static SqlImport.Result Restricted(string file, string db, Action<long, long> progress = null, CancellationToken ct = default(CancellationToken))
        {
            string user, password;
            var err = Database.CreateImportUser(db, out user, out password);
            if (err != null) throw new Exception(err);
            try { return SqlImport.Run(file, db, true, progress, ct, new SqlImport.ImportOptions { User = user, Password = password, SingleDatabase = true }); }
            finally { Database.DropImportUser(user); }
        }

        static RunResult ClientAs(string user, string password, string sql)
        {
            string cnf;
            var p = Database.StartClient("mysql", "--batch --skip-column-names", out cnf, user, password);
            try
            {
                var o = p.StandardOutput.ReadToEndAsync();
                var e = p.StandardError.ReadToEndAsync();
                p.StandardInput.WriteLine(sql);
                p.StandardInput.Close();
                p.WaitForExit(60000);
                return new RunResult { ExitCode = p.ExitCode, Output = o.Result + e.Result };
            }
            finally { File.Delete(cnf); p.Dispose(); }
        }

        static void ServerAccounts(string tag)
        {
            Exec("DROP DATABASE IF EXISTS t_own; DROP DATABASE IF EXISTS `t_wild`; DROP DATABASE IF EXISTS `tXwild`;");
            Check(tag + "Exists / CreateNewDatabase", !Database.Exists("t_own") && Database.CreateNewDatabase("t_own") == null && Database.Exists("T_OWN") &&
                Database.CreateNewDatabase("t_own") == I18n.T("project.own.dbExists", "t_own"));

            var others = Database.OtherUserCount();
            Fresh("t_wild");
            Fresh("tXwild");
            Exec("CREATE TABLE tXwild.secret (a int);");
            string user, password;
            var err = Database.CreateImportUser("t_wild", out user, out password);
            Check(tag + "import account made", err == null && user != null && user.Length <= 32 && user.StartsWith("portly_imp_"), err ?? user);
            var mine = ClientAs(user, password, "CREATE TABLE t_wild.mine (a int); INSERT INTO t_wild.mine VALUES (1); SELECT COUNT(*) FROM t_wild.mine;");
            var sibling = ClientAs(user, password, "INSERT INTO tXwild.secret VALUES (1);");
            Check(tag + "account reaches its database, not the one that matches its _ wildcard",
                mine.Ok && !sibling.Ok && Query("SELECT COUNT(*) FROM tXwild.secret;") == "0", mine.Output + " / " + sibling.Output);
            Check(tag + "import accounts are not counted as users", Database.OtherUserCount() == others, Database.OtherUserCount() + " / " + others);

            // stale accounts: ours go, look-alikes stay
            Exec("CREATE USER 'portly_imp_manual'@'localhost'; CREATE USER 'portly_imp_0123456789abcdeg'@'localhost'; CREATE USER 'portlyximpx0123456789abcdef'@'localhost';");
            Database.DropStaleImportUsers();
            var left = ImportAccounts().Split('\n');
            Check(tag + "stale import accounts dropped, others kept", left.Length == 2 && left.Contains("portly_imp_manual@localhost") &&
                left.Contains("portly_imp_0123456789abcdeg@localhost") && Query("SELECT COUNT(*) FROM mysql.user WHERE User='portlyximpx0123456789abcdef';") == "1", string.Join(",", left));
            Exec("DROP USER 'portly_imp_manual'@'localhost', 'portly_imp_0123456789abcdeg'@'localhost', 'portlyximpx0123456789abcdef'@'localhost';");
            Database.DropImportUser("root");
            Database.DropImportUser("portly_imp_x' OR '1");
            Check(tag + "DropImportUser leaves other accounts alone", Query("SELECT COUNT(*) FROM mysql.user WHERE User='root';") != "0");
            Exec("DROP DATABASE t_own; DROP DATABASE t_wild; DROP DATABASE tXwild;");
        }

        static void ServerNormalDump(string tag)
        {
            Fresh("t_src");
            var script = SqlFile("source.sql",
                "USE t_src;\n" +
                "CREATE TABLE parent (id int PRIMARY KEY AUTO_INCREMENT, name varchar(100), made datetime DEFAULT CURRENT_TIMESTAMP);\n" +
                "CREATE TABLE child (id int PRIMARY KEY AUTO_INCREMENT, parent int, data blob, note text, FOREIGN KEY (parent) REFERENCES parent(id));\n" +
                "CREATE TABLE log (what varchar(200));\n" +
                "INSERT INTO parent (id, name) VALUES (1,'" + Turkish + "'),(2,'it''s \\\\ \"q\"; USE mysql;\\nsource x\\r\\n\\\\! calc');\n" +
                "INSERT INTO child VALUES (1,1,x'00010A0D1A27225CFF80',\"DEFINER=`a`@`b`; --\");\n" +
                "CREATE VIEW names AS SELECT name FROM parent;\n" +
                "DELIMITER ;;\n" +
                "CREATE TRIGGER added AFTER INSERT ON parent FOR EACH ROW BEGIN INSERT INTO log VALUES (NEW.name); INSERT INTO log VALUES ('; DROP'); END;;\n" +
                "CREATE PROCEDURE howmany() BEGIN SELECT COUNT(*) FROM parent; END;;\n" +
                "CREATE FUNCTION twice(x int) RETURNS int DETERMINISTIC RETURN x*2;;\n" +
                "CREATE EVENT nightly ON SCHEDULE EVERY 1 DAY DO DELETE FROM log WHERE what = 'old';;\n" +
                "DELIMITER ;\n");
            var made = SqlImport.Run(script, null, false, null, CancellationToken.None);
            Check(tag + "source database made (DELIMITER with client commands off)", made.Ok && made.Errors == 0, made.Message);

            var bin = Path.Combine(PackageTypes.ActiveDir(Settings.Current.DbEngine), "bin");
            var tool = File.Exists(Path.Combine(bin, OS.Exe("mariadb-dump"))) ? "mariadb-dump" : "mysqldump";
            var dump = Path.Combine(Paths.Tmp, "sqlimp-normal.sql");
            var r = Database.Tool(tool, "--databases t_src --add-drop-database --routines --events --triggers --default-character-set=utf8mb4 --result-file=\"" + dump + "\"", 120000);
            Check(tag + "dumped with " + tool, r.Ok, r.Output);

            var before = Snapshot("t_src");
            Fresh("t_dst");
            var res = Restricted(dump, "t_dst");
            Check(tag + "mysqldump file imported by the restricted account", res.Ok && res.Errors == 0, res.Message);
            var after = Snapshot("t_dst");
            Check(tag + "same rows, blob bytes and objects", after == before, "\n" + before + "\n---\n" + after);
            Check(tag + "source database untouched", Snapshot("t_src") == before);
            Exec("INSERT INTO t_dst.parent (name) VALUES ('new');");
            Check(tag + "view, trigger, procedure and function work after the account is gone",
                Query("SELECT COUNT(*) FROM t_dst.names;") == "3" && Query("SELECT COUNT(*) FROM t_dst.log;") == "2" &&
                Query("CALL t_dst.howmany();") == "3" && Query("SELECT t_dst.twice(21);") == "42",
                Query("SELECT COUNT(*) FROM t_dst.names;") + " " + Query("CALL t_dst.howmany();"));
            var accounts = ImportAccounts();
            var definer = Query("SELECT DEFINER FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA='t_dst';");
            Check(tag + "only the definer account is left, locked", accounts.Split('\n').Length == 1 && accounts == definer &&
                Query("SHOW CREATE USER '" + definer.Replace("@", "'@'") + "';").Contains("ACCOUNT LOCK"), accounts + " / " + definer);

            // a later export of this database loads elsewhere as a whole dump (database engine change)
            var again = Path.Combine(Paths.Tmp, "sqlimp-again.sql");
            r = Database.Tool(tool, "--databases t_dst --add-drop-database --routines --events --triggers --default-character-set=utf8mb4 --result-file=\"" + again + "\"", 120000);
            Exec("DROP DATABASE t_dst;");
            Database.DropStaleImportUsers();
            Check(tag + "account removed once its database is gone", ImportAccounts() == "", ImportAccounts());
            var reload = SqlImport.Run(again, null, true, null, CancellationToken.None);
            Exec("INSERT INTO t_dst.parent (name) VALUES ('more');");
            Check(tag + "export of an imported database reloads and its trigger runs", reload.Ok && Query("SELECT COUNT(*) FROM t_dst.log;") == "4",
                reload.Message + " log=" + Query("SELECT COUNT(*) FROM t_dst.log;"));

            // .gz and .zip of the same dump
            var gz = dump + ".gz";
            using (var g = new GZipStream(File.Create(gz), CompressionMode.Compress)) { var b = File.ReadAllBytes(dump); g.Write(b, 0, b.Length); }
            var zip = dump + ".zip";
            File.Delete(zip);
            using (var z = ZipFile.Open(zip, ZipArchiveMode.Create)) z.CreateEntryFromFile(dump, "dump.sql");
            foreach (var file in new[] { gz, zip })
            {
                Fresh("t_dst");
                int calls = 0;
                res = Restricted(file, "t_dst", (a, b) => calls++);
                Check(tag + Path.GetExtension(file) + " imported with progress", res.Ok && res.Errors == 0 && calls > 0 && Snapshot("t_dst") == before, res.Message);
            }
            Exec("DROP DATABASE t_src; DROP DATABASE t_dst;");
            Database.DropStaleImportUsers();
        }

        static string Snapshot(string db)
        {
            return Query("SELECT id, HEX(name) FROM " + db + ".parent ORDER BY id;") + "\n" +
                   Query("SELECT id, HEX(data), HEX(note) FROM " + db + ".child ORDER BY id;") + "\n" +
                   Query("SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA='" + db + "';") + " " +
                   Query("SELECT ROUTINE_NAME FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA='" + db + "' ORDER BY 1;") + " " +
                   Query("SELECT EVENT_NAME FROM information_schema.EVENTS WHERE EVENT_SCHEMA='" + db + "';");
        }

        static void ServerCharsets(string tag)
        {
            var sql = "CREATE TABLE t (id int, a varchar(100));\nINSERT INTO t VALUES (1,'" + Turkish + "');\n";
            var want = BitConverter.ToString(Encoding.UTF8.GetBytes(Turkish)).Replace("-", "");
            var files = new Dictionary<string, string>
            {
                { "Windows-1254 without SET NAMES", BytesFile("c1.sql", Cp1254(sql)) },
                { "Windows-1254 with SET NAMES latin5", BytesFile("c2.sql", Cp1254("/*!40101 SET NAMES latin5 */;\n" + sql)) },
                { "UTF-8", SqlFile("c3.sql", sql) },
                { "UTF-8 with BOM", SqlFile("c4.sql", sql, new UTF8Encoding(true)) },
                { "UTF-16 LE", SqlFile("c5.sql", "/*!40101 SET NAMES utf8mb4 */;\r\n" + sql.Replace("\n", "\r\n"), Encoding.Unicode) },
                { "UTF-16 BE", SqlFile("c6.sql", sql, Encoding.BigEndianUnicode) },
                { "old Mac line ends", SqlFile("c7.sql", ("-- note\n" + sql).Replace("\n", "\r")) },
            };
            foreach (var f in files)
            {
                Fresh("t_cs");
                var res = Restricted(f.Value, "t_cs");
                var got = Query("SELECT HEX(a) FROM t_cs.t;");
                Check(tag + f.Key + " read back correctly", res.Ok && res.Errors == 0 && got == want, res.Message + " " + got);
            }
            // latin1 tables filled with cp1254 bytes (old Turkish scripts): the bytes stay what they were
            Fresh("t_cs");
            var old = Restricted(BytesFile("c8.sql", Cp1254("CREATE TABLE t (a varchar(100)) DEFAULT CHARSET=latin1;\nINSERT INTO t VALUES ('" + Turkish + "');\n")), "t_cs");
            Check(tag + "latin1 table keeps the original bytes", old.Ok && old.Errors == 0 && Query("SELECT HEX(a) FROM t_cs.t;") == BitConverter.ToString(Cp1254(Turkish)).Replace("-", ""),
                old.Message + " " + Query("SELECT HEX(a) FROM t_cs.t;"));
            // raw bytes in a binary value, as mysqldump writes them without --hex-blob
            Fresh("t_cs");
            var raw = new List<byte>(Encoding.ASCII.GetBytes("/*!40101 SET NAMES utf8mb4 */;\nCREATE TABLE b (d blob);\nINSERT INTO b VALUES (_binary '"));
            var bytes = Enumerable.Range(1, 255).Where(i => i != '\'' && i != '\\' && i != '\r' && i != '\n').Select(i => (byte)i).ToArray();
            raw.AddRange(bytes);
            raw.AddRange(Encoding.ASCII.GetBytes("');\n"));
            var blob = Restricted(BytesFile("c9.sql", raw.ToArray()), "t_cs");
            Check(tag + "raw binary bytes pass unchanged", blob.Ok && blob.Errors == 0 && Query("SELECT HEX(d) FROM t_cs.b;") == BitConverter.ToString(bytes).Replace("-", ""), blob.Message);
            // zero date, table order against the foreign key, 0 as an id: what strict mode would refuse
            Fresh("t_cs");
            var lax = Restricted(SqlFile("c10.sql", "CREATE TABLE c (p int, FOREIGN KEY (p) REFERENCES p(id));\nCREATE TABLE p (id int PRIMARY KEY AUTO_INCREMENT, d datetime NOT NULL);\n" +
                "INSERT INTO c VALUES (0);\nINSERT INTO p VALUES (0,'0000-00-00 00:00:00');\n"), "t_cs");
            Check(tag + "zero dates, id 0 and any table order", lax.Ok && lax.Errors == 0 && Query("SELECT id FROM t_cs.p;") == "0", lax.Message);
            Exec("DROP DATABASE t_cs;");
        }

        static void ServerHostile(string tag)
        {
            Database.DropStaleImportUsers();
            Exec("DROP DATABASE IF EXISTS t_victim;");
            Fresh("t_victim");
            Exec("CREATE TABLE t_victim.keep (a int); INSERT INTO t_victim.keep VALUES (42);");
            var accounts = Query("SELECT CONCAT(User,'@',Host) FROM mysql.user ORDER BY 1;");
            var marker = Path.Combine(Paths.Tmp, "sqlimp-marker").Replace('\\', '/');
            File.Delete(marker);
            var include = SqlFile("include.sql", "CREATE TABLE included (a int);\n");
            var run = (OS.IsWindows ? "cmd /c echo x>\"" + marker.Replace('/', '\\') + "\"" : "touch '" + marker + "'");
            var attacks = new[]
            {
                "CREATE TABLE ok (a int);",
                "DROP DATABASE t_victim;",
                "DROP DATABASE",
                "  t_victim;",
                "/*!50000 DROP */ /*!50000 DATABASE t_victim */;",
                "DROP TABLE t_victim.keep;",
                "DELETE FROM t_victim.keep;",
                "CREATE USER 'evil'@'localhost';",
                "GRANT ALL ON *.* TO 'evil'@'localhost';",
                "GRANT ALL ON t_victim.* TO CURRENT_USER();",
                "SET PASSWORD FOR 'root'@'localhost' = 'x';",
                "SELECT 'x' INTO OUTFILE '" + marker + "';",
                "LOAD DATA INFILE '" + include.Replace('\\', '/') + "' INTO TABLE ok;",
                "LOAD DATA LOCAL INFILE '" + include.Replace('\\', '/') + "' INTO TABLE ok;",
                "INSERT INTO ok SELECT LENGTH(LOAD_FILE('" + include.Replace('\\', '/') + "'));",
                "SET GLOBAL general_log_file = '" + marker + "';",
                "\\! " + run,
                "system " + run,
                "  SYSTEM " + run,
                "SELECT 1; \\! " + run,
                "/*! \\! " + run + " */;",
                "source " + include,
                "\\. " + include,
                "tee " + marker,
                "\\T " + marker,
                "pager " + run,
                "SELECT 1 \\P " + run,
                "edit",
                "DELIMITER \\!",
                "DELIMITER ;",
                "CREATE TABLE after_all (a int);",
            };
            Fresh("t_bad");
            var res = Restricted(SqlFile("hostile.sql", string.Join("\n", attacks) + "\nUSE mysql;\nDELETE FROM user;\n"), "t_bad");
            Check(tag + "hostile dump: statements fail, the import goes on", res.Ok && res.Errors > 5 && res.OtherDatabases == null &&
                Query("SHOW TABLES FROM t_bad LIKE 'after_all';") == "after_all", res.Errors + " " + res.Message);
            Check(tag + "hostile dump: other database intact", Query("SELECT a FROM t_victim.keep;") == "42", Query("SELECT a FROM t_victim.keep;"));
            Check(tag + "hostile dump: accounts intact, none left over", Query("SELECT CONCAT(User,'@',Host) FROM mysql.user ORDER BY 1;") == accounts, Query("SELECT CONCAT(User,'@',Host) FROM mysql.user ORDER BY 1;"));
            Check(tag + "hostile dump: no program ran, no file written or read", !File.Exists(marker) && Query("SHOW TABLES FROM t_bad LIKE 'included';") == "" &&
                Query("SELECT COUNT(*) FROM t_bad.ok WHERE a IS NOT NULL;") == "0", "marker " + File.Exists(marker) + " rows " + Query("SELECT COUNT(*) FROM t_bad.ok;"));

            // client commands are off for root imports too
            foreach (var line in new[] { "\\! " + run, "system " + run, "source " + include, "\\. " + include })
                SqlImport.Run(SqlFile("root.sql", line + "\n;\nSELECT 1;\n"), "t_bad", true, null, CancellationToken.None);
            Check(tag + "client commands off for a root import", !File.Exists(marker) && Query("SHOW TABLES FROM t_bad LIKE 'included';") == "");
            // "connect" would log in again, possibly on another host, with the password of the import
            foreach (var line in new[] { "connect mysql 192.0.2.1", "\\r mysql 192.0.2.1", "\\u mysql" })
                SqlImport.Run(SqlFile("connect.sql", line + "\n;\nCREATE TABLE IF NOT EXISTS stayed (a int);\n"), "t_bad", true, null, CancellationToken.None);
            Check(tag + "a dump cannot connect elsewhere", Query("SHOW TABLES FROM t_bad LIKE 'stayed';") == "stayed" && Query("SHOW TABLES FROM mysql LIKE 'stayed';") == "");
            Exec("DROP TABLE t_bad.stayed;");
            var bare = SqlImport.Run(SqlFile("use.sql", "use t_bad\r\nCREATE TABLE IF NOT EXISTS used (a int);\r\n"), null, false, null, CancellationToken.None);
            Check(tag + "use without a semicolon still works", bare.Ok && Query("SHOW TABLES FROM t_bad LIKE 'used';") == "used", bare.Message);

            // second database: stop there
            Fresh("t_bad");
            res = Restricted(SqlFile("multi.sql", "USE `one`;\nCREATE TABLE a (x int);\nUSE `t_victim`;\nDROP TABLE keep;\n"), "t_bad");
            Check(tag + "second database stops the import", !res.Ok && res.OtherDatabases == "one, t_victim" && Query("SELECT a FROM t_victim.keep;") == "42" && ImportAccounts() == "",
                res.OtherDatabases + " " + res.Message);
            // an events that would fire later runs with the rights of its database only
            Fresh("t_bad");
            res = Restricted(SqlFile("event.sql", "CREATE TABLE t (a int);\nCREATE EVENT grab ON SCHEDULE AT CURRENT_TIMESTAMP + INTERVAL 1 DAY DO DELETE FROM t_victim.keep;\n"), "t_bad");
            var definer = Query("SELECT DEFINER FROM information_schema.EVENTS WHERE EVENT_SCHEMA='t_bad';");
            Check(tag + "event of a dump keeps a locked account of its database as definer", definer.StartsWith("portly_imp_") &&
                Query("SHOW GRANTS FOR '" + definer.Replace("@", "'@'") + "';").IndexOf("t_victim", StringComparison.Ordinal) < 0, definer + " " + res.Message);
            Exec("DROP DATABASE t_bad; DROP DATABASE t_victim;");
            Database.DropStaleImportUsers();
        }

        static void ServerSharedRights(string tag, bool mariaDb)
        {
            Exec("DROP DATABASE IF EXISTS test_shop; CREATE DATABASE test_shop; CREATE TABLE test_shop.keep (a int); INSERT INTO test_shop.keep VALUES (42);");
            Fresh("t_shared");
            Fresh("t_pub");
            const string defaults = "SELECT COUNT(*) FROM mysql.db WHERE User IN ('PUBLIC','') AND Db IN ('test','test\\\\_%');";
            const string own = "SELECT COUNT(*) FROM mysql.db WHERE User='PUBLIC' AND Db='t_shared';";
            if (mariaDb)
            {
                // what mysql_install_db leaves in a data folder, and a grant the user made on purpose
                Exec("GRANT ALL PRIVILEGES ON `test`.* TO PUBLIC; GRANT ALL PRIVILEGES ON `test\\_%`.* TO PUBLIC; GRANT SELECT ON t_shared.* TO PUBLIC;");
                Check(tag + "the default rights of every account are there before the import", Query(defaults) == "2", Query(defaults));
            }
            var res = Restricted(SqlFile("testdb.sql", "DELETE FROM test_shop.keep;\nDROP TABLE test_shop.keep;\n/*!50000 DROP */ DATABASE test_shop;\n" +
                "DROP\nDATABASE test_shop;\nCREATE TABLE done (a int);\n"), "t_pub");
            Check(tag + "a dump cannot touch a test_... database", res.Ok && res.Errors >= 2 && Query("SELECT a FROM test_shop.keep;") == "42" &&
                Query("SHOW TABLES FROM t_pub;") == "done", res.Errors + " " + res.Message + " " + Query("SELECT a FROM test_shop.keep;"));
            if (mariaDb)
            {
                Check(tag + "default rows removed, the user's own grant to PUBLIC stays", Query(defaults) == "0" && Query(own) == "1", Query(defaults) + " " + Query(own));
                Exec("REVOKE SELECT ON t_shared.* FROM PUBLIC;");
            }
            else
            {
                // MySQL: a mandatory role would give the import account rights of its own
                Exec("CREATE ROLE t_role; GRANT SELECT, DELETE ON test_shop.* TO t_role; SET GLOBAL mandatory_roles = 't_role';");
                try
                {
                    string user, password;
                    var err = Database.CreateImportUser("t_pub", out user, out password);
                    Check(tag + "no import account when it would get a role", err != null && user == null && err.Contains("t_role") && !err.Contains("portly_imp_") && ImportAccounts() == "", err ?? "no error");
                }
                finally { Exec("SET GLOBAL mandatory_roles = ''; DROP ROLE t_role;"); }
            }
            Exec("DROP DATABASE test_shop; DROP DATABASE t_shared; DROP DATABASE t_pub;");
        }

        static void ServerLineEnds(string tag)
        {
            // a CR LF file with raw line ends inside a string (serialized PHP), comments, conditional comments and DELIMITER
            var value = "a:1:{s:4:\"x\r\ny\";}\r\n-- not a comment\r\nDELIMITER $$\r\n\\! x";
            var sql = "-- comment with 'quote'\r\n# another\r\n/* block\r\n comment */\r\n/*!40101 SET NAMES utf8mb4 */;\r\n" +
                      "CREATE TABLE t (a text) /*!50100 COMMENT='x' */;\r\nCREATE TABLE log (n int);\r\n" +
                      "INSERT INTO t VALUES ('a:1:{s:4:\"x\r\ny\";}\r\n-- not a comment\r\nDELIMITER $$\r\n\\\\! x');\r\n" +
                      "DELIMITER ;;\r\n/*!50003 CREATE*/ /*!50003 TRIGGER tr AFTER INSERT ON t FOR EACH ROW BEGIN\r\n  INSERT INTO log VALUES (1);\r\n  INSERT INTO log VALUES (2);\r\nEND */;;\r\n" +
                      "DELIMITER ;\r\nINSERT INTO t VALUES ('z');\r\n";
            var want = BitConverter.ToString(Encoding.UTF8.GetBytes(value)).Replace("-", "");
            var file = SqlFile("crlf.sql", sql);
            foreach (var restricted in new[] { true, false })
            {
                Fresh("t_crlf");
                var res = restricted ? Restricted(file, "t_crlf") : SqlImport.Run(file, "t_crlf", false, null, CancellationToken.None);
                var got = Query("SELECT HEX(a) FROM t_crlf.t WHERE a <> 'z';");
                Check(tag + "CR LF inside a string is kept, DELIMITER and comments work (" + (restricted ? "import account" : "root") + ")",
                    res.Ok && res.Errors == 0 && got == want && Query("SELECT COUNT(*) FROM t_crlf.log;") == "2", res.Message + " " + got + " log " + Query("SELECT COUNT(*) FROM t_crlf.log;"));
            }
            // quoted collations as some tools write them
            Fresh("t_crlf");
            var made = Restricted(SqlFile("coll.sql", "CREATE TABLE u (a varchar(9) COLLATE 'utf8mb4_uca1400_ai_ci') COLLATE='utf8mb4_uca1400_ai_ci';\n" +
                "CREATE TABLE v (a varchar(9)) COLLATE = \"utf8mb4_0900_ai_ci\";\n"), "t_crlf");
            Check(tag + "quoted collations of the other server are accepted", made.Ok && made.Errors == 0, made.Message);
            Exec("DROP DATABASE t_crlf;");
            Database.DropStaleImportUsers();
        }

        static void ServerErrorsAndCancel(string tag)
        {
            Fresh("t_err");
            var file = BytesFile("err.sql", Cp1254("SELECT 1;\n\nTHIS IS NOT SQL 'ş';\nSELECT 3;\n"));
            var res = SqlImport.Run(file, "t_err", false, null, CancellationToken.None);
            Check(tag + "error line and text of the original file", !res.Ok && res.Line == 3 && res.Statement == "THIS IS NOT SQL 'ş';", res.Line + " " + res.Statement);
            res = Restricted(file, "t_err");
            Check(tag + "force: failed statements counted", res.Ok && res.Errors == 1 && res.Line == 3, res.Errors + " " + res.Message);
            res = SqlImport.Run(file, "t_err", true, null, CancellationToken.None, new SqlImport.ImportOptions { User = "portly_imp_0000000000000000", Password = "no", SingleDatabase = true });
            Check(tag + "a login that fails is a failure, also with force", !res.Ok && res.Message.StartsWith("ERROR"), res.Message);

            var slow = SqlFile("slow.sql", "CREATE TABLE s (a int);\nINSERT INTO s SELECT SLEEP(120);\n" + string.Concat(Enumerable.Repeat("INSERT INTO s VALUES (1);\n", 200000)));
            var cts = new CancellationTokenSource(2000);
            var watch = Stopwatch.StartNew();
            res = Restricted(slow, "t_err", null, cts.Token);
            Exec("DROP DATABASE t_err;");
            Check(tag + "cancel stops quickly and leaves nothing running", res.Cancelled && !res.Ok && watch.ElapsedMilliseconds < 20000 && ImportAccounts() == "",
                watch.ElapsedMilliseconds + " ms " + res.Message);

            // one line larger than the read buffer
            Fresh("t_err");
            var big = new string('ş', 3000000);
            res = Restricted(SqlFile("big.sql", "CREATE TABLE b (a longtext);\nINSERT INTO b VALUES ('" + big + "');"), "t_err");
            Check(tag + "a 6 MB line and a last line without newline", res.Ok && res.Errors == 0 && Query("SELECT CHAR_LENGTH(a) FROM t_err.b;") == big.Length.ToString(), res.Message);
            Exec("DROP DATABASE t_err;");
        }
    }
}
