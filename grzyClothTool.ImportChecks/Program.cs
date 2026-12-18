using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using grzyClothTool.Shared;
using grzyClothTool.Models;
using grzyClothTool.Helpers;
using MessagePack;

internal static class Program
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static void Reject(Action action, string message)
    {
        try { action(); } catch (InvalidDataException) { return; } catch (InvalidOperationException) { return; }
        throw new Exception(message);
    }

    private static async Task CheckBlrpOutfit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var fixture = Directory.CreateTempSubdirectory("blrp-exact-outfit-check-");
        var startup = Path.Combine(BlrpOutfitRequest.RequestDirectory, $"{Guid.NewGuid():N}.json");
        var twinA = fixture.CreateSubdirectory("collection_a");
        var twinB = fixture.CreateSubdirectory("collection_b");
        string Make(DirectoryInfo folder, string name)
        {
            string f = Path.Combine(folder.FullName, name);
            File.WriteAllText(f, "fixture");
            return f;
        }
        try
        {
            string older = Make(twinA, "jbib_030_u.ydd");
            string exact = Make(twinB, "jbib_030_u.ydd");
            string mainYtd = Make(twinB, "jbib_diff_030_a_uni.ytd");
            string altYtd = Make(twinB, "jbib_diff_030_b_uni.ytd");
            string prop = Make(twinB, "p_ph_l_hand_030.ydd");
            var first = new BlrpOutfitRequest("male", [new(older, false, 11, [])]);
            var next = new BlrpOutfitRequest("female",
                [new(exact, false, 11, [mainYtd, altYtd]), new(prop, true, 11, [])]);

            Directory.CreateDirectory(BlrpOutfitRequest.RequestDirectory);
            File.WriteAllText(startup, JsonSerializer.Serialize(first), System.Text.Encoding.UTF8);
            var cold = BlrpOutfitRequest.ReadStartupFile(startup);
            Check(!File.Exists(startup) && cold.GenderName == "male" && cold.Items.Single().ModelPath == older,
                "Cold preview failed to consume its request or changed the selected model.");

            string pipeName = BlrpOutfitRequest.PipeName(Environment.ProcessId);
            using var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.In, 1,
                System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
            using var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.Out);
            var accept = server.WaitForConnectionAsync(token);
            await client.ConnectAsync(token);
            await accept;
            using var writer = new BinaryWriter(client, System.Text.Encoding.UTF8, leaveOpen: true);
            var liveRead = BlrpOutfitRequest.ReadPipeAsync(server, token);
            writer.Write(JsonSerializer.Serialize(next));
            var live = await liveRead;
            Check(live.GenderName == "female" && live.Items[0].ModelPath == exact
                && live.Items[0].TexturePaths.SequenceEqual(new[] { mainYtd, altYtd })
                && live.Items[1].ModelPath == prop && live.Items[1].IsProp && live.Items[1].Slot == 11,
                "Live preview lost collection, variant order, gender or the distinction between a component and prop slot.");

            File.WriteAllText(startup, JsonSerializer.Serialize(new BlrpOutfitRequest("female", [next.Items[0], next.Items[0]])));
            Reject(() => BlrpOutfitRequest.ReadStartupFile(startup), "Duplicate component slot should be rejected.");
            File.Delete(altYtd);
            File.WriteAllText(startup, JsonSerializer.Serialize(next));
            Reject(() => BlrpOutfitRequest.ReadStartupFile(startup), "Missing texture should reject the entire request.");

            var incorrect = new CodeWalker.GameFiles.Drawable { Name = "jbib_029_u" };
            var expected = new CodeWalker.GameFiles.Drawable { Name = "other export name" };
            var ydd = new CodeWalker.GameFiles.YddFile
            {
                Drawables = [incorrect, expected],
                Dict = new() { [CodeWalker.GameFiles.JenkHash.GenHash("jbib_030_u")] = expected }
            };
            Check(ReferenceEquals(CWHelper.SelectExactDrawable(ydd, $"collection_b^{Path.GetFileName(exact)}"), expected),
                "An exact drawable dictionary hit must win over the first mesh.");
            Reject(() => CWHelper.SelectExactDrawable(ydd, "jbib_031_u.ydd"),
                "Ambiguous YDD must not silently select a different mesh.");

            using var oversized = new MemoryStream();
            using var badWriter = new BinaryWriter(oversized, System.Text.Encoding.UTF8, leaveOpen: true);
            badWriter.Write7BitEncodedInt(BlrpOutfitRequest.MaxBytes + 1);
            oversized.Position = 0;
            var rejected = false;
            try { await BlrpOutfitRequest.ReadPipeAsync(oversized, token); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "An oversized pipe request must be rejected before allocating its payload.");
            Console.WriteLine("BLRP exact outfit fixtures passed (cold, live, collection, gender, slots, variants, malformed requests).");
        }
        finally
        {
            File.Delete(startup);
            fixture.Delete(recursive: true);
        }
    }

    private static async Task CheckBlrpAssets(string[] paths)
    {
        var shapes = new List<(int Polygons, uint Hash)>();
        for (int i = 0; i < paths.Length; i++)
        {
            var path = Path.GetFullPath(paths[i]);
            bool isProp = i == 2;
            int slot = isProp ? 0 : 11;
            var textures = FileHelper.FindMatchingTextures(path, isProp ? "p_head" : "jbib", isProp).Order().ToArray();
            Check(textures.Length > 0, "Select a fixture that has real textures.");
            var item = await FileHelper.CreateDrawableAsync(path, grzyClothTool.Enums.SexType.female, isProp, slot,
                FileHelper.GetDrawableNumberFromFileName(path) ?? 0, exactTexturePaths: textures, directPreview: true);
            Check(item.FullFilePath == path && item.TypeNumeric == slot && item.IsProp == isProp
                && item.Textures.First().FullFilePath == textures[0], "Drawable factory changed the requested identity.");
            var ydd = CWHelper.CreateYddFile(item, exact: true, out var model);
            var textureDictionary = CWHelper.CreateYtdFile(item.Textures[0], item.Textures[0].DisplayName)?.TextureDict;
            Check(textureDictionary?.Textures?.data_items?.Length > 0, "Renderer handoff had no usable texture.");
            Check(item.FullFilePath == path && ydd.Dict.ContainsValue(model) && model.DrawableModels?.High != null,
                "Renderer handoff did not receive geometry from the requested YDD.");
            var polygons = model.DrawableModels.High.SelectMany(mesh => mesh.Geometries).Sum(geometry => (int)geometry.IndicesCount / 3);
            Check(polygons > 0, "Renderer handoff received empty geometry.");
            shapes.Add((polygons, ydd.Dict.First(entry => ReferenceEquals(entry.Value, model)).Key));
        }
        Check(shapes[0] != shapes[1], "Replacing a component in the same slot did not deliver distinct geometry.");
        Console.WriteLine("Three actual YDD/YTD renderer handoffs verified: two successive replacements in component slot 11 and a prop in slot 0.");
    }

    private static void CheckAppearance()
    {
        var application = new System.Windows.Application();
        var test = new System.Windows.Window { ShowInTaskbar = false };
        var extra = new System.Windows.ResourceDictionary { ["themeCheckUnrelatedResource"] = "kept" };
        application.Resources.MergedDictionaries.Add(extra);
        var settings = grzyClothTool.Properties.Settings.Default;
        string previousMode = settings.ThemeMode;
        bool previousLegacy = settings.IsDarkMode;
        try
        {
            Check(ThemePreferences.Parse("", legacyDark: true) == AppAppearance.Dark
                && ThemePreferences.Parse("", legacyDark: false) == AppAppearance.System, "Appearance migration corrupted legacy preference.");
            Check(ThemePreferences.IsDark(AppAppearance.System, true) && !ThemePreferences.IsDark(AppAppearance.System, false)
                && ThemePreferences.IsDark(AppAppearance.Dark, false) && !ThemePreferences.IsDark(AppAppearance.Light, true), "Windows appearance resolution failed.");

            grzyClothTool.App.SetThemePreference(AppAppearance.System);
            test.Content = new grzyClothTool.Views.SettingsWindow();
            var panel = (grzyClothTool.Views.SettingsWindow)test.Content;
            var system = (System.Windows.Controls.RadioButton)panel.FindName("SystemThemeOption");
            var light = (System.Windows.Controls.RadioButton)panel.FindName("LightThemeOption");
            var dark = (System.Windows.Controls.RadioButton)panel.FindName("DarkThemeOption");
            Check(system.IsChecked == true, "Appearance setting was not reflected by the selector.");
            light.IsChecked = true;
            settings.Reload();
            Check(settings.ThemeMode == "Light" && grzyClothTool.App.Theme == AppAppearance.Light
                && system.IsChecked == false && application.Resources.MergedDictionaries[0].Source.ToString().EndsWith("/Light.xaml"), "Light option did not persist or apply.");
            dark.IsChecked = true;
            settings.Reload();
            Check(settings.ThemeMode == "Dark" && grzyClothTool.App.Theme == AppAppearance.Dark
                && light.IsChecked == false && application.Resources.MergedDictionaries[0].Source.ToString().EndsWith("/Dark.xaml"), "Dark option did not persist or apply.");
            var reopened = new grzyClothTool.Views.SettingsWindow();
            Check(((System.Windows.Controls.RadioButton)reopened.FindName("DarkThemeOption")).IsChecked == true, "Reopened settings did not select Dark.");
            system.IsChecked = true;
            settings.Reload();
            string expected = ThemePreferences.WindowsUsesDarkApps() ? "/Dark.xaml" : "/Light.xaml";
            Check(settings.ThemeMode == "System" && dark.IsChecked == false &&
                application.Resources.MergedDictionaries[0].Source.ToString().EndsWith(expected), "System option did not follow the current Windows setting.");
            Check(ReferenceEquals(application.Resources.MergedDictionaries.Last(), extra), "Theme update removed unrelated resources.");
            test.Content = null;
            Console.WriteLine("PASS: appearance controls apply and persist System, Light and Dark, respect Windows and reopen on the saved mode.");
        }
        finally
        {
            settings.ThemeMode = previousMode;
            settings.IsDarkMode = previousLegacy;
            settings.Save();
            test.Close();
            application.Shutdown();
        }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--appearance-check"))
        {
            try { CheckAppearance(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            return;
        }
        if (args.Length == 4 && args[0] == "--blrp-outfit-asset-check")
        {
            try { CheckBlrpAssets(args[1..]).GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            return;
        }
        if (args.Contains("--blrp-outfit-check")) { try { CheckBlrpOutfit().GetAwaiter().GetResult(); } catch(Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; } return; }
        if (args.Contains("--base-preview-check")) { CheckBasePreview(); return; }
        var temp = Path.Combine(Path.GetTempPath(), "grzy-durty-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var source = new JsonObject
        {
            ["SaveVersion"] = 5, ["ProjectName"] = "Fixture", ["ClothData"] = new JsonArray(
                new JsonObject { ["Id"] = Guid.NewGuid().ToString(), ["TargetGender"] = 1,
                    ["ClothType"] = 1, ["DrawableType"] = 12, ["Position"] = 7, ["Name"] = "Hat",
                    ["MainPath"] = "hat.ydd", ["Textures"] = new JsonArray(new JsonObject {
                        ["Id"] = Guid.NewGuid().ToString(), ["Position"] = 0, ["FilePath"] = "hat.ytd", ["OriginalFileName"] = "Polka dots" }) })
        };
        var fixture = Path.Combine(temp, "fixture.dctproj");
        void WriteFixture(MessagePackCompression compression = MessagePackCompression.Lz4BlockArray) =>
            File.WriteAllBytes(fixture, MessagePackSerializer.ConvertFromJson(source.ToJsonString(),
                MessagePackSerializerOptions.Standard.WithCompression(compression)));
        foreach (var compression in new[] { MessagePackCompression.None, MessagePackCompression.Lz4Block, MessagePackCompression.Lz4BlockArray })
        {
            WriteFixture(compression);
            var reader = new DurtyProjectConverter(fixture);
            var save = reader.Prepare(temp, "Fixture");
            var d = save["Addons"][0]["Drawables"][0];
            Check(d["Sex"].GetValue<int>() == 0 && d["TypeNumeric"].GetValue<int>() == 0, "DCT female / prop head mapping");
            Check(d["Number"].GetValue<int>() == 0 && reader.Warnings.Count > 1, "Slot normalization warning");
            Check(reader.MissingAssets.Count == 2, "Missing assets must be reported");
            Reject(() => reader.WriteProject(save, Path.Combine(temp, "must-not-exist"), fixture), "Missing assets must block conversion");
            Check(!Directory.Exists(Path.Combine(temp, "must-not-exist")), "Failed preflight must not write output");
        }
        source["ClothData"][0]["DrawableType"] = 15; WriteFixture();
        Reject(() => new DurtyProjectConverter(fixture).Prepare(temp, "Fixture"), "Do not guess unverified prop enum mappings");
        source["ClothData"][0]["DrawableType"] = 12;
        source["ClothData"][0]["MainPath"] = "../escape.ydd"; WriteFixture();
        Reject(() => new DurtyProjectConverter(fixture).Prepare(temp, "Fixture"), "Reject path traversal");
        source["SaveVersion"] = 99; WriteFixture();
        Reject(() => new DurtyProjectConverter(fixture), "Reject unknown versions");
        Console.WriteLine("PASS: compression variants, mapping, numbering, missing assets, path traversal, schema validation.");

        if (args.Length < 2) return;
        var actual = new DurtyProjectConverter(args[0]);
        var project = actual.Prepare(args[1], "julyticketsolving (Durty import)");
        Check(actual.Clothes.Count == 25 && actual.TextureCount == 460, "Sample counts");
        Check(actual.MissingAssets.Count == 0, "Sample assets must all exist");
        // Use a temporary metadata-only save beside the real asset folder to exercise native deserialization.
        foreach (var d in project["Addons"][0]["Drawables"].AsArray())
        {
            d["FilePath"] = Path.Combine(args[1], d["FilePath"].GetValue<string>());
            foreach (var t in d["Textures"].AsArray()) t["FilePath"] = Path.Combine(args[1], t["FilePath"].GetValue<string>());
        }
        var native = JsonSerializer.Deserialize<AddonManager>(project.ToJsonString());
        Check(native.Addons.Sum(a => a.Drawables.Count) == 25, "Native loader model count");
        Check(native.Addons.SelectMany(a => a.Drawables).Sum(d => d.Textures.Count) == 460, "Native loader texture count");
        var all = native.Addons.SelectMany(a => a.Drawables).ToList();
        Check(all.All(d => d.Sex == grzyClothTool.Enums.SexType.female), "Sample female mapping");
        Check(all.Count(d => d.IsProp && d.TypeNumeric == 0) == 1, "Sample prop mapping");
        Check(all.SelectMany(d => d.Textures).Any(t => t.DisplayName == "Polka Dawt"), "Custom texture names survive native load");
        var roundTrip = JsonSerializer.Deserialize<AddonManager>(JsonSerializer.Serialize(native));
        Check(roundTrip.Addons.SelectMany(a => a.Drawables).SelectMany(d => d.Textures).Any(t => t.DisplayName == "Polka Dawt"), "Texture names survive save/reopen");
        Check(all.Where(d => d.EnableHighHeels).Count() == 1 && all.Any(d => d.EnableHairScale), "Heels and hair options preserved");
        Check(Math.Abs(all.Single(d => d.EnableHairScale).HairScaleValue - 0.4f) < 0.0001f, "Hair cut sign convention");
        Console.WriteLine("PASS: real sample, all 485 assets, native model load and save/reopen.");
        RenderModes(native, temp);
        var buildRoot = Path.Combine(temp, "build");
        var builder = new BuildResourceHelper("durty_conversion_check", buildRoot, new Progress<int>(), grzyClothTool.Enums.BuildResourceType.FiveM, false);
        var build = builder.BuildFiveMResource();
        var buildFrame = new System.Windows.Threading.DispatcherFrame();
        var buildTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        var deadline = DateTime.UtcNow.AddSeconds(60);
        buildTimer.Tick += (_, _) => { if (build.IsCompleted || DateTime.UtcNow > deadline) { buildTimer.Stop(); buildFrame.Continue = false; } };
        buildTimer.Start(); System.Windows.Threading.Dispatcher.PushFrame(buildFrame);
        Check(build.IsCompleted, "Build timed out"); build.GetAwaiter().GetResult();
        Check(Directory.GetFiles(buildRoot, "*.ydd", SearchOption.AllDirectories).Length == 25, "Build must keep all model files");
        Check(Directory.GetFiles(buildRoot, "*.ytd", SearchOption.AllDirectories).Length == 460, "Build must keep all textures without collisions");
        Console.WriteLine("PASS: FiveM build contains all 25 models and 460 textures.");
        if (args.Length > 2)
        {
            project = actual.Prepare(args[1], Path.GetFileName(args[2]));
            actual.WriteProject(project, args[2], args[0]);
            Console.WriteLine("Converted project: " + args[2]);
        }
    }

    private static void CheckBasePreview()
    {
        var assembly = System.Reflection.Assembly.Load("CodeWalker");
        var type = assembly.GetType("CodeWalker.CustomPedsForm", true)!;
        using var form = (System.Windows.Forms.Form)Activator.CreateInstance(type)!;
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var inputs = (System.Windows.Forms.NumericUpDown[])type.GetField("_baseComponentInputs", fields)!.GetValue(form)!;
        Check(inputs.Length == 12 && inputs.Select(n => (int)n.Tag).SequenceEqual(Enumerable.Range(0, 12)), "All base component slots must be present");
        Check(inputs.All(n => n.Minimum == -1) && inputs[11].Name == "base_jbib", "JBIB and explicit empty selection");
        var settingsType = assembly.GetType("CodeWalker.Properties.Settings", true)!;
        var settings = settingsType.GetProperty("Default")!.GetValue(null)!;
        var property = settingsType.GetProperty("BaseComponents")!;
        var old = property.GetValue(settings);
        try
        {
            property.SetValue(settings, "0,1,2,3,4,5,6,7,8,9,10,11;11,10,9,8,7,6,5,4,3,2,1,0");
            var getter = type.GetMethod("GetBaseComponentDefault", fields)!;
            Check((int)getter.Invoke(form, [11, 0]) == 11 && (int)getter.Invoke(form, [11, 1]) == 0, "Separate gender defaults");
            property.SetValue(settings, "broken");
            Check((int)getter.Invoke(form, [11, 0]) == -1, "Invalid settings fall back to empty new slot");
        }
        finally { property.SetValue(settings, old); }
        var panel = (System.Windows.Forms.Control)type.GetField("ToolsOptionsTabPage", fields)!.GetValue(form)!;
        using var snapshot = new System.Windows.Forms.Panel { Size = new System.Drawing.Size(310, 1050) };
        foreach (System.Windows.Forms.Control control in panel.Controls.Cast<System.Windows.Forms.Control>().ToArray()) snapshot.Controls.Add(control);
        snapshot.CreateControl(); snapshot.PerformLayout();
        var path = Path.Combine(Path.GetTempPath(), "blrp-base-components.png");
        using var bitmap = new System.Drawing.Bitmap(snapshot.Width, snapshot.Height);
        snapshot.DrawToBitmap(bitmap, new System.Drawing.Rectangle(0, 0, snapshot.Width, snapshot.Height));
        bitmap.Save(path);
        Console.WriteLine("PASS: all 12 base slots, empty option, separate gender defaults and malformed settings. Preview: " + path);
    }

    private static void RenderModes(AddonManager native, string folder)
    {
        var app = new System.Windows.Application();
        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary {
            Source = new Uri("pack://application:,,,/grzyClothTool;component/Themes/Dark.xaml") });
        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary {
            Source = new Uri("pack://application:,,,/grzyClothTool;component/Themes/Shared.xaml") });
        typeof(grzyClothTool.MainWindow).GetField("_addonManager", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.SetValue(null, native);
        var manager = grzyClothTool.MainWindow.AddonManager;
        manager.Addons = native.Addons;
        manager.ProjectName = native.ProjectName;
        manager.IsExternalProject = true;
        manager.SelectedAddon = manager.Addons[0];
        manager.SelectedAddon.SelectedDrawable = manager.SelectedAddon.Drawables.First(d => d.TypeNumeric == 11);
        var old = SettingsHelper.Instance.ClassicClothView;
        try
        {
            var view = new grzyClothTool.Views.ProjectWindow { Width = 1400, Height = 900 };
            foreach (var classic in new[] { false, true, false })
            {
                SettingsHelper.Instance.ClassicClothView = classic;
                view.Measure(new System.Windows.Size(1400, 900));
                view.Arrange(new System.Windows.Rect(0, 0, 1400, 900));
                view.UpdateLayout();
                var frame = new System.Windows.Threading.DispatcherFrame();
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start(); System.Windows.Threading.Dispatcher.PushFrame(frame);
                view.UpdateLayout();
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(1400, 900, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bmp.Render(view);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                var path = Path.Combine(folder, classic ? "classic.png" : "standard.png");
                using var output = File.Create(path); encoder.Save(output);
                Console.WriteLine("Rendered " + path);
            }
        }
        finally { SettingsHelper.Instance.ClassicClothView = old; }
    }
}
