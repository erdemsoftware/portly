using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Portly.Core;
using Portly.Desktop.Forms;
using Portly.Desktop.UI;
using Portly.Services;
using Portly.Tools;

namespace Portly.UiTests
{
    static partial class Program
    {
        // ------------------------------------------------------------------ New project > My own files (engine replaced)

        /// <summary>The fake engine and file pickers behind one New project window.</summary>
        sealed class FakeImport
        {
            public readonly Dictionary<string, ProjectImport.Source> Sources = new Dictionary<string, ProjectImport.Source>();
            public string Pick;                          // what the next folder / zip picker returns
            public string SqlPick;
            public List<string> Databases = new List<string> { "shop_db" };
            public bool DbRunning = true, DbInstalled = true, StartWorks = true;
            public int Starts;
            public string Problem;                       // what Validate answers
            public ProjectImport.Options Ran;
            public ManualResetEventSlim Hold;            // the run waits here until released or cancelled
            public ManualResetEventSlim SlowInspect;     // Inspect of "slow" waits here
            public volatile bool SlowDone, CleanedUp;

            public void Attach(NewProjectForm f)
            {
                var h = f.Hooks;
                h.PickFolder = w => Task.FromResult(Pick);
                h.PickZip = w => Task.FromResult(Pick);
                h.PickSql = w => Task.FromResult(SqlPick);
                h.DbRunning = () => DbRunning;
                h.DbInstalled = () => DbInstalled;
                h.StartDb = () => { Starts++; DbRunning = StartWorks; return Task.CompletedTask; };
                h.ListDatabases = () => Databases.ToList();
                h.FreeDbName = (wanted, existing) =>
                {
                    var name = wanted;
                    for (int i = 2; existing.Contains(name, StringComparer.OrdinalIgnoreCase); i++) name = wanted + "_" + i;
                    return name;
                };
                h.Inspect = (path, ct) =>
                {
                    if (path.EndsWith("slow"))
                    {
                        SlowInspect.Wait(TimeSpan.FromSeconds(30));
                        SlowDone = true;   // deliberately returns a result although it was cancelled
                    }
                    return Sources[path];
                };
                h.Validate = o => Problem;
                h.Run = async (o, progress, ct) =>
                {
                    Ran = o;
                    progress(I18n.T("project.own.copying", "412", "1,842"), 412, 1842);
                    if (Hold != null)
                    {
                        try { await Task.Run(() => Hold.Wait(ct)); }
                        catch (OperationCanceledException)
                        {
                            await Task.Delay(300);   // the clean-up of a cancelled import
                            CleanedUp = true;
                            throw;
                        }
                    }
                    var text = I18n.T("project.own.done", o.Name, "https://" + o.Name + ".localhost") + "\n\n" + I18n.T("project.own.details") + "\n" +
                               I18n.T("project.own.server") + ": 127.0.0.1\n" + I18n.T("project.own.db") + ": " + (o.DbName ?? "-");
                    return new ProjectImport.Result { SiteName = o.Parent == null ? o.Name : o.Parent + "/" + o.Name, DbName = o.DbName, Text = text };
                };
            }
        }

        static ProjectImport.Source FakeSource(string path, string name, bool wordpress = true, string sql = "shop.sql", string engine = "MySQL")
        {
            var s = new ProjectImport.Source
            {
                Path = path, IsZip = path.EndsWith(".zip"), Files = 1842, Bytes = 96L * 1024 * 1024, SuggestedName = name,
                Config = new ProjectConfig
                {
                    Kind = wordpress ? "wordpress" : "other", File = wordpress ? "wp-config.php" : "config.php",
                    Engine = engine, DbName = "shop_db", CanPatch = wordpress,
                },
            };
            if (sql != null) s.SqlCandidates.Add(path.EndsWith(".zip") ? sql : Path.Combine(path, sql));
            return s;
        }

        static readonly string Fake = OS.IsWindows ? @"C:\own-files-test\" : "/own-files-test/";

        static NewProjectForm OpenNewProject(FakeImport fake)
        {
            Click(NeedButton(Win, I18n.T("main.newProject")));
            var form = WaitDialog<NewProjectForm>();
            if (form == null) throw new Exception("New project dialog did not open");
            fake?.Attach(form);
            return form;
        }

        static void PickTile(NewProjectForm f, string key = null) { Click(NeedButton(f, I18n.T(key ?? "project.ownShort"))); }

        static void Choose(NewProjectForm f, FakeImport fake, string path, string button = "project.own.pickFolder")
        {
            fake.Pick = path;
            Click(NeedButton(f, I18n.T(button)));
        }

        static Button CreateButton(Window f) { return NeedButton(f, I18n.T("project.create")); }
        static TextBox NameBox(Window f) { return All<TextBox>(f).First(); }
        static TextBox DbBox(Window f) { return All<TextBox>(f).First(t => NameOf(t) == I18n.T("project.own.dbName")); }
        static ComboBox SqlCombo(Window f) { return All<ComboBox>(f).First(c => NameOf(c) == I18n.T("project.own.sql")); }
        static CheckBox DbCheck(Window f) { return FindCheck(f, I18n.T("project.createDb")); }
        static CheckBox PatchCheck(Window f) { return FindCheck(f, I18n.T("project.own.patch", "wp-config.php")); }
        static CheckBox WpCheck(Window f, string name) { return FindCheck(f, I18n.T("project.own.wpUrl", "https://" + name + ".localhost")); }
        static string Shown(Window f) { return string.Join(" | ", All<TextBlock>(f).Where(t => t.IsEffectivelyVisible).Select(t => t.Text).Where(t => !string.IsNullOrEmpty(t))); }
        static bool Sees(Window f, string key, params object[] args) { return Shown(f).Contains(I18n.T(key, args)); }
        static bool Visible(Control c) { return c != null && c.IsEffectivelyVisible; }

        static void Answer(string mustContain, bool yes, string check)
        {
            var m = WaitMessage(15);
            var text = m == null ? "no dialog" : TextOf(m);
            Check(check, m != null && text.Contains(Head(mustContain)), text);
            if (m != null) Click(NeedButton(m, I18n.T(yes ? "common.yes" : "common.no")));
        }

        static void Flow_OwnFiles()
        {
            GoTo("sites");
            var fake = new FakeImport { SlowInspect = new ManualResetEventSlim() };
            string shop = Fake + "shop", zip = Fake + "blog.zip", bad = Fake + "bad", slow = Fake + "slow", sqlite = Fake + "notes", inPlace = Fake + "group/old";
            fake.Sources[shop] = FakeSource(shop, "shop");
            fake.Sources[zip] = FakeSource(zip, "blog", false);
            fake.Sources[zip].ContentRoot = "backup/public_html";
            fake.Sources[bad] = new ProjectImport.Source { Path = bad, Problem = I18n.T("project.own.badEmpty") };
            fake.Sources[slow] = FakeSource(slow, "slow");
            fake.Sources[sqlite] = FakeSource(sqlite, "notes", false, "data.sql", "SQLite");
            fake.Sources[inPlace] = FakeSource(inPlace, "old");
            fake.Sources[inPlace].InPlace = true;
            fake.Sources[inPlace].InPlaceSite = "group/old";

            // ---- the tile and back again
            var f = OpenNewProject(fake);
            var db = DbCheck(f);
            Click(db);   // the user's choice before the tile
            var full = FindCheck(f, I18n.T("project.wpFull"));
            Click(NeedButton(f, "WordPress"));
            Check("own: WordPress offers the full install", Visible(full));
            PickTile(f);
            Check("own: the JavaScript tiles make room, a link stays", FindButton(f, "Vue") == null && FindButton(f, "JavaScript (Node.js)") != null);
            Click(NeedButton(f, "JavaScript (Node.js)"));
            Check("own: the link brings the JavaScript tiles back", FindButton(f, "Vue") != null && FindButton(f, I18n.T("project.own.pickFolder")) != null);
            PickTile(f, "project.blankShort");
            PickTile(f);
            Check("own: the panel shows and \"Install completely\" hides", FindButton(f, I18n.T("project.own.pickFolder")) != null && !Visible(full));
            Check("own: Create waits for a source", !CreateButton(f).IsEffectivelyEnabled);
            PickTile(f, "project.blankShort");
            Check("own: another tile restores the window", FindButton(f, I18n.T("project.own.pickFolder")) == null && CreateButton(f).IsEffectivelyEnabled
                && db.IsChecked != true && db.IsEffectivelyVisible && db.IsEffectivelyEnabled && (string)db.Content == I18n.T("project.createDb")
                && FindButton(f, "Vue") != null && FindButton(f, "JavaScript (Node.js)") == null && (NameBox(f).Text ?? "") == "");
            Click(db);
            PickTile(f);

            // ---- a usable folder
            Choose(f, fake, shop);
            Check("own: the files are counted", WaitFor(() => Sees(f, "project.own.size", "1,842", Ui.FormatBytes(96L * 1024 * 1024)), 10), Shown(f));
            Check("own: name suggested", NameBox(f).Text == "shop", NameBox(f).Text);
            Check("own: the found SQL file is preselected", SqlCombo(f).SelectedItem.ToString().Contains("shop.sql"), SqlCombo(f).SelectedItem.ToString());
            Check("own: the database box reads \"Create a database\"", (string)db.Content == I18n.T("project.own.createDb") && db.IsEffectivelyVisible);
            Check("own: database box ticked and locked", db.IsChecked == true && !db.IsEffectivelyEnabled);
            Check("own: taken config name gets a free one", DbBox(f).Text == "shop_db_2", DbBox(f).Text);
            Check("own: config and address options", Visible(PatchCheck(f)) && PatchCheck(f).IsChecked == true && Visible(WpCheck(f, "shop")));
            Type(DbBox(f), "SHOP_DB");
            Check("own: an existing database blocks Create", Sees(f, "project.own.dbExists", "SHOP_DB") && !CreateButton(f).IsEffectivelyEnabled, Shown(f));
            Click(NeedButton(f, I18n.T("project.own.dbUse", "shop_db_2")));
            Check("own: the free name is taken over", DbBox(f).Text == "shop_db_2" && CreateButton(f).IsEffectivelyEnabled);
            Type(DbBox(f), "bad name");
            Check("own: an invalid database name blocks Create", Sees(f, "project.own.dbInvalid") && !CreateButton(f).IsEffectivelyEnabled);
            Type(DbBox(f), "mine");
            Type(NameBox(f), "myshop");
            Check("own: the address option follows the name", Visible(WpCheck(f, "myshop")));
            Check("own: a typed database name stays", DbBox(f).Text == "mine", DbBox(f).Text);

            // ---- a zip: the user's name stays; without SQL the database box is free
            Choose(f, fake, zip, "project.own.pickZip");
            WaitFor(() => Sees(f, "project.own.webRoot", "backup/public_html"), 10);
            Check("own: website folder inside the zip is named", Sees(f, "project.own.webRoot", "backup/public_html"), Shown(f));
            Check("own: a typed name is not overwritten", NameBox(f).Text == "myshop", NameBox(f).Text);
            Check("own: nothing to write for another config", PatchCheck(f) == null || !Visible(PatchCheck(f)));
            SqlCombo(f).SelectedIndex = 0;
            Pump(100);
            Check("own: \"No database file\" unlocks the database box", db.IsEffectivelyEnabled && db.IsChecked == true);
            Click(db);
            Check("own: without a database no name is asked", !Visible(DbBox(f)) && CreateButton(f).IsEffectivelyEnabled);
            fake.SqlPick = Fake + "elsewhere/dump.sql";
            Click(NeedButton(f, I18n.T("project.own.sqlPick")));
            Check("own: a picked SQL file is selected and ticks the box", SqlCombo(f).SelectedItem.ToString() == "dump.sql" && db.IsChecked == true && !db.IsEffectivelyEnabled);
            fake.SqlPick = Fake + "elsewhere/dump.txt";
            Click(NeedButton(f, I18n.T("project.own.sqlPick")));
            var warn = WaitMessage(10);
            Check("own: another kind of file is refused", warn != null && TextOf(warn).Contains(Head(I18n.T("sqlimp.badFile"))), warn == null ? "" : TextOf(warn));
            if (warn != null) Click(NeedButton(warn, I18n.T("common.ok")));

            // ---- unusable source
            Choose(f, fake, bad);
            WaitFor(() => Sees(f, "project.own.badEmpty"), 10);
            Check("own: the problem is shown and Create blocked", Sees(f, "project.own.badEmpty") && !CreateButton(f).IsEffectivelyEnabled && !Visible(SqlCombo(f)), Shown(f));

            // ---- a newer choice wins over a slow, cancelled check
            Choose(f, fake, slow);
            Check("own: \"Checking the files...\" while inspecting", Sees(f, "project.own.counting") || Shown(f).Contains(I18n.T("project.own.counting")), Shown(f));
            Check("own: Create waits during the check", !CreateButton(f).IsEffectivelyEnabled);
            Choose(f, fake, sqlite);
            WaitFor(() => Sees(f, "project.own.engineHint", "SQLite"), 10);
            fake.SlowInspect.Set();
            WaitFor(() => fake.SlowDone, 10);
            Pump(400);
            Check("own: the late result of the cancelled check is ignored", Shown(f).Contains(sqlite) && !Shown(f).Contains(slow), Shown(f));
            Check("own: SQLite script, no database preselected", SqlCombo(f).SelectedIndex == 0 && db.IsChecked != true && db.IsEffectivelyEnabled);

            // ---- a folder that is already a project
            Choose(f, fake, inPlace);
            WaitFor(() => Sees(f, "project.own.inPlace"), 10);
            Type(NameBox(f), "other");
            Check("own: in place the name is locked", Sees(f, "project.own.inPlace") && NameBox(f).IsReadOnly && NameBox(f).Text == "old", NameBox(f).Text);
            Check("own: in place the address is the existing one", Shown(f).Contains("old.group.localhost"), Shown(f));
            Choose(f, fake, shop);
            WaitFor(() => !NameBox(f).IsReadOnly && Shown(f).Contains(shop), 10);
            Check("own: another folder unlocks the name and brings the typed one back", !NameBox(f).IsReadOnly && NameBox(f).Text == "myshop", NameBox(f).Text);
            var open = FindCheck(f, I18n.T("project.openAfter"));
            Click(open);
            Shot("own-filled", f);

            // ---- create: server stopped, started, cancelled during the copy
            fake.DbRunning = false;
            fake.Hold = new ManualResetEventSlim();
            Click(CreateButton(f));
            Answer(I18n.T("project.own.dbStart"), true, "own: offers to start the database server");
            Check("own: the import runs with progress", WaitFor(() => fake.Ran != null && Sees(f, "project.own.copying", "412", "1,842"), 15), Shown(f));
            var bar = All<ProgressBar>(f).FirstOrDefault(p => p.IsEffectivelyVisible);
            Check("own: progress bar moves", bar != null && bar.Value > 200 && bar.Value < 250);
            Check("own: Create and the fields are locked", !CreateButton(f).IsEffectivelyEnabled && !NameBox(f).IsEffectivelyEnabled);
            Check("own: the database was started once", fake.Starts == 1);
            Shot("own-running", f);
            Click(NeedButton(f, I18n.T("common.cancel")));
            Check("own: cancel says nothing was added", WaitFor(() => Sees(f, "project.own.cancelled"), 15), Shown(f));
            Check("own: the form stays filled in", NameBox(f).Text == "myshop" && DbBox(f).Text == "mine" && CreateButton(f).IsEffectivelyEnabled && OpenWindows().Contains(f));

            // ---- the server does not start: asked, the SQL file is not dropped silently
            fake.DbRunning = false;
            fake.StartWorks = false;
            fake.Hold = null;
            fake.Ran = null;
            Click(CreateButton(f));
            Answer(I18n.T("project.own.dbStart"), false, "own: asks before starting");
            var q = WaitMessage(10);
            Check("own: without a database, names the SQL file that is left out", q != null && TextOf(q).Contains(I18n.T("project.own.sqlNotImported", "shop.sql")), q == null ? "" : TextOf(q));
            if (q != null) Click(NeedButton(q, I18n.T("common.no")));
            Pump(200);
            Check("own: \"No\" creates nothing", fake.Ran == null && OpenWindows().Contains(f) && CreateButton(f).IsEffectivelyEnabled);

            // ---- validation problem from the engine
            fake.DbRunning = true;
            fake.Problem = I18n.T("project.own.noSpace", "2 GB", "1 GB");
            Click(CreateButton(f));
            var p2 = WaitMessage(10);
            Check("own: the engine's objection is shown", p2 != null && TextOf(p2).Contains("2 GB") && fake.Ran == null, p2 == null ? "" : TextOf(p2));
            if (p2 != null) Click(NeedButton(p2, I18n.T("common.ok")));
            fake.Problem = null;

            // ---- closing while it runs: cancel, clean up, then close
            fake.Hold = new ManualResetEventSlim();
            Click(CreateButton(f));
            WaitFor(() => fake.Ran != null, 15);
            PressEscape(f);
            Check("own: the window stays during the clean-up", OpenWindows().Contains(f) || fake.CleanedUp);
            Check("own: then it closes", WaitFor(() => !OpenWindows().Contains(f), 15) && fake.CleanedUp);

            // ---- full run: options, result window, Copy, CreatedName
            fake.Hold = null;
            fake.Ran = null;
            f = OpenNewProject(fake);
            PickTile(f);
            Choose(f, fake, shop);
            WaitFor(() => CreateButton(f).IsEffectivelyEnabled, 10);
            Click(FindCheck(f, I18n.T("project.openAfter")));
            Click(CreateButton(f));
            var result = WaitDialog<ImportResultForm>();
            Check("own: the result window opens", result != null);
            var o = fake.Ran;
            Check("own: options as chosen", o != null && o.Name == "shop" && o.Parent == null && o.CreateDb && o.DbName == "shop_db_2"
                && o.SqlFile == fake.Sources[shop].SqlCandidates[0] && o.PatchConfig && o.WpReplaceUrl);
            if (result != null)
            {
                var box = All<TextBox>(result).First();
                Check("own: the result text is there, read only", box.IsReadOnly && box.Text.Contains("127.0.0.1") && box.Text.Contains("shop_db_2"), box.Text);
                Check("own: it has a Copy button", FindButton(result, I18n.T("dbui.copy")) != null);
                Shot("own-result", result);
                Click(NeedButton(result, I18n.T("common.close")));
            }
            Check("own: all windows close", WaitFor(() => OpenWindows().Count == 0, 15, false));
            Check("own: the project name is reported", f.CreatedName == "shop", f.CreatedName);

            // ---- server down and refused, then "create without a database": says so in the result; in place
            fake.DbRunning = false;
            fake.StartWorks = false;
            fake.Ran = null;
            f = OpenNewProject(fake);
            PickTile(f);
            Choose(f, fake, inPlace);
            WaitFor(() => CreateButton(f).IsEffectivelyEnabled, 10);
            Click(FindCheck(f, I18n.T("project.openAfter")));
            Click(CreateButton(f));
            Answer(I18n.T("project.own.dbStart"), true, "own: start offered");
            Answer(I18n.T("project.mysqlOff"), true, "own: start failed, asks to go on without");
            result = WaitDialog<ImportResultForm>();
            o = fake.Ran;
            Check("own: in place without database", o != null && o.Name == "old" && o.Parent == "group" && !o.CreateDb && o.SqlFile == null && o.DbName == null && !o.PatchConfig);
            Check("own: the result says the SQL file was left out", result != null && All<TextBox>(result).First().Text.Contains(I18n.T("project.own.sqlNotImported", "shop.sql")));
            if (result != null) Click(NeedButton(result, I18n.T("common.close")));
            WaitFor(() => OpenWindows().Count == 0, 15, false);
            Check("own: in place reports the existing site", f.CreatedName == "group/old", f.CreatedName);

            OwnFilesShots();
        }

        /// <summary>Light, dark, small height, Turkish, Arabic and the result window, for a look by eye.</summary>
        static void OwnFilesShots()
        {
            Action<string, string, ThemeVariant, double> take = (name, lang, theme, maxHeight) =>
            {
                I18n.Load(lang);
                Portly.Desktop.UI.Theme.Apply(Application.Current, theme == ThemeVariant.Dark ? "dark" : "light");
                var form = (NewProjectForm)OwnFilesPreview.Preview();
                if (maxHeight > 0) form.MaxHeight = maxHeight;
                form.Show(Win);
                Pump(500);
                Shot(name, form);
                if (maxHeight == 0)
                {
                    var scroll = All<ScrollViewer>(form).First();
                    Check("own: fits a 1080p screen without scrolling (" + name + ")", scroll.Extent.Height <= scroll.Viewport.Height + 1 && form.Bounds.Height <= 992,
                        scroll.Extent.Height + " / " + scroll.Viewport.Height + " / window " + form.Bounds.Height);
                }
                if (maxHeight > 0)
                {
                    var create = CreateButton(form);
                    var at = create.TranslatePoint(new Point(0, create.Bounds.Height), form);
                    Check("own: small screen keeps the buttons in view", at != null && at.Value.Y <= form.Bounds.Height, at + " / " + form.Bounds.Height);
                }
                form.Close();
                var result = ImportResultForm.Preview();
                if (maxHeight > 0) result.MaxHeight = maxHeight;
                result.Show(Win);
                Pump(400);
                Shot(name + "-result", result);
                result.Close();
                Pump(100);
            };
            try
            {
                take("own-light-en", "en", ThemeVariant.Light, 0);
                take("own-dark-en", "en", ThemeVariant.Dark, 0);
                take("own-small-en", "en", ThemeVariant.Light, 470);
                take("own-light-tr", "tr", ThemeVariant.Light, 0);
                take("own-dark-de", "de", ThemeVariant.Dark, 0);
                take("own-light-ar", "ar", ThemeVariant.Light, 0);
            }
            finally
            {
                I18n.Load("en");
                Portly.Desktop.UI.Theme.Apply(Application.Current, "light");
            }
        }

        // ------------------------------------------------------------------ My own files with the real engine

        static void Flow_OwnFilesReal()
        {
            var work = Path.Combine(Path.GetTempPath(), "portly-ui-own-src-" + Environment.ProcessId, "ownreal");
            if (Directory.Exists(Path.GetDirectoryName(work))) Directory.Delete(Path.GetDirectoryName(work), true);
            Directory.CreateDirectory(work);
            File.WriteAllText(Path.Combine(work, "index.php"), "<?php $m = new mysqli('127.0.0.1', 'root', '', 'ownreal_db', " + Settings.Current.MysqlPort + "); " +
                "echo 'item=' . $m->query('SELECT name FROM item')->fetch_row()[0];");
            File.WriteAllText(Path.Combine(work, "config.php"), "<?php\n$db_name = 'ownreal_db';\n");
            File.WriteAllText(Path.Combine(work, "ownreal.sql"), "CREATE TABLE item (name VARCHAR(20));\nINSERT INTO item VALUES ('apple');\n");

            try { ProjectImport.Inspect(work, CancellationToken.None); }
            catch (NotImplementedException) { Skip("own (real engine)", "ProjectImport is not implemented yet"); return; }

            var target = Path.Combine(Paths.Www, "ownreal");
            if (Directory.Exists(target)) Directory.Delete(target, true);
            if (!_webReady) { Skip("own (real engine)", "packages missing"); return; }
            if (ServiceManager.MySql.State != ServiceState.Running) ServiceManager.StartAsync(ServiceManager.MySql).GetAwaiter().GetResult();
            Database.Sql("DROP DATABASE IF EXISTS `ownreal_db`;");
            GoTo("sites");
            var f = OpenNewProject(null);
            f.Hooks.PickFolder = w => Task.FromResult(work);
            PickTile(f);
            Click(NeedButton(f, I18n.T("project.own.pickFolder")));
            Check("own real: the folder is usable", WaitFor(() => CreateButton(f).IsEffectivelyEnabled, 60), Shown(f));
            Check("own real: name and database filled in", NameBox(f).Text == "ownreal" && (DbBox(f).Text ?? "") != "", NameBox(f).Text + " / " + DbBox(f).Text);
            Type(DbBox(f), "ownreal_db");
            var open = FindCheck(f, I18n.T("project.openAfter"));
            if (open.IsChecked == true) Click(open);
            Click(CreateButton(f));
            var result = WaitDialog<ImportResultForm>(120);
            Check("own real: the result window opens", result != null, string.Join(" ", OpenWindows().OfType<MessageDialog>().Select(TextOf)));
            if (result == null) return;
            Shot("own-real-result", result);
            Click(NeedButton(result, I18n.T("common.close")));
            Check("own real: the window closes", WaitFor(() => OpenWindows().Count == 0, 20, false));
            Check("own real: the files are copied, the source stays", File.Exists(Path.Combine(target, "index.php")) && File.Exists(Path.Combine(work, "index.php")));
            Check("own real: no staging folder is left", !Directory.GetDirectories(Paths.Www, ".portly-import-*").Any());
            Check("own real: the card appears", WaitFor(() => SiteCardOf("ownreal") != null, 60));
            if (WaitFor(() => ServiceManager.Web.State == ServiceState.Running && ServiceManager.Php.State == ServiceState.Running, 60))
            {
                var body = FetchRetry("ownreal.localhost", b => b.Contains("item=apple"), 60);
                Check("own real: the site answers with the imported data", body.Contains("item=apple"), body);
            }
            else Skip("own real: the address answers", "web server not running");
        }
    }
}
