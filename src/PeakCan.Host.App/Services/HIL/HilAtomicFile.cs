using System.IO;

namespace PeakCan.Host.App.Services.HilHistory;

internal static class HilAtomicFile
{
    internal static void Write(string path, Action<Stream> write, bool overwrite, CancellationToken ct)
    {
        var destination = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        ct.ThrowIfCancellationRequested();
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output) write(output);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}
