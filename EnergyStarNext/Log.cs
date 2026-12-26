namespace EnergyStarNext;

internal static class Log
{
    private static readonly object Gate = new();
    public static bool Echo;

    private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnergyStarNext");
    public static string FilePath => Path.Combine(Dir, "energy.log");

    public static void Info(string msg)
    {
        lock (Gate)
        {
            string line = $"{DateTime.Now:HH:mm:ss} {msg}";
            if (Echo) Console.WriteLine(line);
            try
            {
                Directory.CreateDirectory(Dir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 1024 * 1024) File.Move(FilePath, FilePath + ".old", true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd} {line}\r\n");
            }
            catch { }
        }
    }
}
