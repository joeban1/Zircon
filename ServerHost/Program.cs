using System.Diagnostics;
using Library;
using Server.Envir;

namespace Zircon.ServerHost;

internal static class Program
{
    /// <summary>Held for as long as the host runs. Deploy and publish scripts hold the same file while they work.</summary>
    public const string LockFile = "host.lock";

    /// <summary>Creating this file asks a running host to stop the server and close.</summary>
    public const string StopFile = "stop.request";

    /// <summary>Written just before a requested stop closes the program, to say whether everything was saved.</summary>
    public const string ReceiptFile = "stop.receipt";

    private static FileStream _lock;

    [STAThread]
    private static void Main(string[] args)
    {
        //Some paths follow the working folder and others the program folder. Make them the same before anything is read.
        Environment.CurrentDirectory = AppContext.BaseDirectory;

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ShowError("Something went wrong in the window. The server keeps running.", e.Exception);

        bool start = args.Contains("--start");

        if (!TryLock(start ? TimeSpan.FromSeconds(30) : TimeSpan.Zero))
        {
            MessageBox.Show("The server is already open, or a deploy or database publish is still running.", "Zircon Server", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            File.Delete(StopFile);
            File.Delete(ReceiptFile);

            HostConfig.Load();

            Application.Run(new MainForm(start));
        }
        catch (Exception ex)
        {
            ShowError("The server window could not open.", ex);
        }
        finally
        {
            _lock.Dispose();
        }
    }

    private static bool TryLock(TimeSpan wait)
    {
        Stopwatch watch = Stopwatch.StartNew();

        while (true)
        {
            try
            {
                _lock = new FileStream(LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                if (watch.Elapsed >= wait) return false;
                Thread.Sleep(200);
            }
        }
    }

    /// <summary>
    /// Opens a fresh copy of this program that starts the server by itself. The simulation keeps too much in static
    /// fields to be started twice in one process with confidence.
    /// </summary>
    public static void Relaunch()
    {
        Process.Start(new ProcessStartInfo(Environment.ProcessPath, "--start") { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false });
    }

    private static void ShowError(string what, Exception ex)
    {
        try
        {
            File.AppendAllText("HostErrors.txt", $"[{DateTime.Now:F}] {what}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }

        SEnvir.Log($"{what} {ex.Message}");
        MessageBox.Show($"{what}\n\n{ex.Message}\n\nDetails are in HostErrors.txt.", "Zircon Server", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
