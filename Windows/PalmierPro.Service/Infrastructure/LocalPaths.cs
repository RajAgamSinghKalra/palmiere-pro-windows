namespace PalmierPro.Windows.Infrastructure;

public sealed class LocalPaths
{
    public LocalPaths(string? root = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Root = root ?? Path.Combine(local, "PalmierPro");
        Data = Path.Combine(Root, "data");
        Plugins = Path.Combine(Root, "plugins");
        Staging = Path.Combine(Root, "staging");
        Logs = Path.Combine(Root, "logs");

        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Plugins);
        Directory.CreateDirectory(Staging);
        Directory.CreateDirectory(Logs);
    }

    public string Root { get; }
    public string Data { get; }
    public string Plugins { get; }
    public string Staging { get; }
    public string Logs { get; }
    public string PairingToken => Path.Combine(Root, "bridge.token");
    public string Database => Path.Combine(Data, "palmier.db");
}
