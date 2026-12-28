using Sunder.Companions;

namespace Sunder.App.Services;

internal sealed class DesktopCompanionLayout : ICompanionLayout
{
    private static string FileName(Guid device) => AppLocalState.GetPath("companion-layout", $"{device:N}.json");

    public string? Read(Guid device)
    {
        var file = new FileInfo(FileName(device));
        return file is { Exists: true, Length: <= 65536 } ? File.ReadAllText(file.FullName) : null;
    }

    public void Write(Guid device, string? text)
    {
        var path = FileName(device);
        if (text is null)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, text);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public void IconFailed() => AppSessionLog.WriteError("Could not load a remote package view icon.");
}
