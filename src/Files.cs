using System.IO.Compression;
using System.Reflection;
namespace TwitchLite;

/// Where the app keeps its settings and player files. The single .exe carries the player inside and unpacks it once.
public static class Files
{
    const string Version = "1"; // raise this when the packed player files change
    static Stream Packed => Assembly.GetExecutingAssembly().GetManifestResourceStream("engine.zip");
    static readonly bool Single = Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains("engine.zip");
    public static readonly string Home = !Single ? AppContext.BaseDirectory : Environment.GetEnvironmentVariable("TWITCHLITE_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwitchLite");
    public static readonly string Engine = Path.Combine(Home, Single ? "engine" + Version : "engine");

    /// Returns null when ready, or what went wrong.
    public static string Prepare()
    {
        if (!Single || Directory.Exists(Engine)) return null;
        using var f = new Form { Text = "TwitchLite", ClientSize = new Size(360, 90), FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen, ControlBox = false };
        f.Controls.Add(new Label { Text = "Getting ready. This only happens the first time.", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter });
        string error = null;
        f.Shown += async (_, _) =>
        {
            // Unpack beside the final folder and rename at the end, so an interrupted start never leaves half a player.
            var tmp = Engine + "-" + Environment.ProcessId;
            try { await Task.Run(() => { Directory.CreateDirectory(Home); using var s = Packed; using var z = new ZipArchive(s); z.ExtractToDirectory(tmp); try { Directory.Move(tmp, Engine); } catch (IOException) when (Directory.Exists(Engine)) { Directory.Delete(tmp, true); } }); }
            catch (Exception e) { error = e.Message; try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { } }
            f.Close();
        };
        f.ShowDialog(); return error;
    }
}
