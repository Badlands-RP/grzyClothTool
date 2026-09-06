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

    [STAThread]
    private static void Main(string[] args)
    {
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
