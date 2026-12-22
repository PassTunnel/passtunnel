using System.Reflection;
using Avalonia.Platform.Storage;

namespace PassTunnel.App.Pictures;

/// Avalonia makes the file that a drag brings, and lets nobody else do it. This one has only a name and a path.
internal class DraggedFile : DispatchProxy
{
    private string path = "";

    public static IStorageFile At(string path)
    {
        var file = Create<IStorageFile, DraggedFile>();
        ((DraggedFile)(object)file).path = path;
        return file;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? arguments) => method?.Name switch
    {
        "get_Name" => System.IO.Path.GetFileName(path),
        "get_Path" => new Uri(path),
        "Dispose" => null,
        _ => throw new NotSupportedException(method?.Name)
    };
}
