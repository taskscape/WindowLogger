namespace WindowLogger.Shared.IO;

public static class AtomicFile
{
    public static void Write(string path, Action<string> write)
    {
        string destination = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}{Path.GetExtension(destination)}");
        try
        {
            write(temporary);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
