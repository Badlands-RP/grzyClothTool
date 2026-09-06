using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using grzyClothTool.Controls;
using grzyClothTool.Shared;
using Microsoft.Win32;
using static grzyClothTool.Controls.CustomMessageBox;

namespace grzyClothTool.Helpers;

public static class DurtyImportHelper
{
    public static async Task<bool> ImportAsync(string path)
    {
        if (!SaveHelper.CheckUnsavedChangesMessage()) return false;
        var root = PersistentSettingsHelper.Instance.MainProjectsFolder;
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            throw new InvalidOperationException("Set Main Projects Folder in Settings before importing a Durty project.");
        var reader = await Task.Run(() => new DurtyProjectConverter(path));
        var name = Path.GetFileNameWithoutExtension(path) + " (Durty import)";
        var baseName = name;
        for (var n = 2; Directory.Exists(Path.Combine(root, name)) || File.Exists(Path.Combine(root, name)); n++)
            name = baseName + " " + n;
        var assetFolder = reader.SuggestedAssetFolders(path).FirstOrDefault(Directory.Exists) ?? Path.GetDirectoryName(path);
        var project = await Task.Run(() => reader.Prepare(assetFolder, name));
        while (reader.MissingAssets.Count > 0)
        {
            var folder = new OpenFolderDialog
            {
                Title = $"{reader.MissingAssets.Count} missing assets — select Durty's data folder",
                InitialDirectory = assetFolder
            };
            if (folder.ShowDialog(MainWindow.Instance) != true)
            {
                Show($"Import cancelled: {reader.MissingAssets.Count} files are missing.\n\nThe .dctproj contains references only. Select the matching clothproject folder's data subfolder.\n\nExample: {reader.MissingAssets[0]}",
                    "Durty project needs its assets", CustomMessageBoxButtons.OKOnly, CustomMessageBoxIcon.Warning);
                return false;
            }
            assetFolder = Directory.Exists(Path.Combine(folder.FolderName, "data")) ? Path.Combine(folder.FolderName, "data") : folder.FolderName;
            project = await Task.Run(() => reader.Prepare(assetFolder, name));
        }
        var destination = Path.Combine(root, name);
        ProgressHelper.Start("Converting Durty project");
        try
        {
            await Task.Run(() => reader.WriteProject(project, destination, path));
            await SaveHelper.LoadSaveFileAsync(Path.Combine(destination, "autosave.json"));
            MainWindow.NavigationHelper.Navigate("Project");
            ProgressHelper.Stop("Durty project converted in {0}", true);
            foreach (var warning in reader.Warnings) LogHelper.Log(warning, Views.LogType.Warning);
            Show($"Imported {reader.Clothes.Count} drawables and {reader.TextureCount} textures into {name}.\n\n" +
                string.Join("\n\n", reader.Warnings.Take(5)) +
                $"\n\nFull report: {Path.Combine(destination, "durty-import-report.txt")}\n\nUse View > Classic (Durty-style) for the compact layout.",
                "Durty import complete", CustomMessageBoxButtons.OKOnly, CustomMessageBoxIcon.Warning);
            return true;
        }
        catch
        {
            ProgressHelper.Stop("Durty import failed", false);
            throw;
        }
    }
}
