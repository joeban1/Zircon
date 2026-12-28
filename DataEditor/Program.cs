using System.Text.Json;
using Server.Envir;
using Zircon.DatabaseTools;

namespace Zircon.DataEditor;

internal sealed class EditorSettings
{
    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "DataEditor.json");

    /// <summary>Holds the working copy, its earlier versions and exports.</summary>
    public string WorkFolder { get; set; } = "";

    /// <summary>A game client, for the maps and pictures the map window draws.</summary>
    public string ClientFolder { get; set; } = "";

    public bool Maximized { get; set; } = true;

    public static EditorSettings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<EditorSettings>(File.ReadAllText(FilePath)) ?? new EditorSettings();
        }
        catch (JsonException)
        {
        }

        return new EditorSettings();
    }

    public void Save() => File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));

    public void Apply()
    {
        Config.ClientPath = ClientFolder;
        Config.MapPath = Path.Combine(ClientFolder, "Map");
    }
}

internal static class Program
{
    /// <summary>DataEditor [work folder]</summary>
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ShowError(e.Exception);

        EditorSettings settings = EditorSettings.Load();
        if (args.Length > 0) settings.WorkFolder = Path.GetFullPath(args[0]);

        while (string.IsNullOrWhiteSpace(settings.WorkFolder))
        {
            using FolderBrowserDialog dialog = new() { Description = "Choose a folder for the working copy of the database. Keep it away from the game folders.", UseDescriptionForTitle = true };
            if (dialog.ShowDialog() != DialogResult.OK) return;
            settings.WorkFolder = dialog.SelectedPath;
            settings.Save();
        }

        settings.Apply();
        Directory.CreateDirectory(settings.WorkFolder);

        FileStream only;

        try
        {
            only = new FileStream(Path.Combine(settings.WorkFolder, "editor.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            MessageBox.Show("This working copy is already open in another window.", "Zircon Data Editor", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        MainForm window = new(settings);

#if DEBUG
        int all = Array.IndexOf(args, "--open-all");
        if (all > 0) window.Shown += (_, _) => window.BeginInvoke(() => window.OpenEverything(args[all + 1]));

        int picture = Array.IndexOf(args, "--picture");
        if (picture > 0) window.Shown += (_, _) => window.BeginInvoke(() => window.TakePicture(int.Parse(args[picture + 1]), args[picture + 2]));
#endif

        using (only) Application.Run(window);
    }

    private static void ShowError(Exception ex)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "EditorErrors.txt"), $"[{DateTime.Now:F}]{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }

        MessageBox.Show(ex is EditProblem ? ex.Message : $"Something went wrong:\n\n{ex.Message}\n\nDetails are in EditorErrors.txt.", "Zircon Data Editor", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
