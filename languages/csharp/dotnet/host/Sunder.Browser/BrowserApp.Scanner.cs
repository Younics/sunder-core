using System.Runtime.InteropServices.JavaScript;
using Sunder.App.Services;
using Sunder.Companions;
using ZXing;

namespace Sunder.Browser;

public sealed partial class BrowserApp
{
    private static BarcodeReaderGeneric? _reader;
    private static CompanionInvitation? _scanned;

    [JSImport("scan", "launch")]
    private static partial Task<string> Scan();

    [JSImport("stopScan", "launch")]
    private static partial void StopScan();

    private static async Task<(CompanionInvitation? Invitation, bool Paste)> ScanInvitationAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_reader is not null) throw new InvalidOperationException();
        _reader = new() { Options = { PossibleFormats = [BarcodeFormat.QR_CODE] } };
        try
        {
            var action = await Scan().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (action != "review") return (null, action == "paste");
            var invitation = _scanned;
            _scanned = null;
            return (invitation, false);
        }
        finally
        {
            _reader = null;
            _scanned?.Dispose();
            _scanned = null;
            StopScan();
        }
    }

    // Only a status goes back to the camera dialog. Neither the decoded text
    // nor the invitation is bound to a control, navigated to or sent to a peer.
    [JSExport]
    internal static string ReadFrame(byte[] pixels)
    {
        const int side = 560;
        try
        {
            if (_reader is null || _scanned is not null || pixels.Length != side * side * 4) return "";
            var result = _reader.Decode(pixels, side, side, RGBLuminanceSource.BitmapFormat.RGBA32);
            if (result is null) return "";
            var invitation = CompanionInvitation.ParseLink(result.Text);
            if (_hosts?.Selected?.Host.Profile.Host.Id == invitation.Host.Id
                || _hosts?.Profiles.Any(row => row.Host.Profile.Host.Id == invitation.Host.Id) == true)
            {
                invitation.Dispose();
                return "saved";
            }
            _scanned = invitation;
            return "review";
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { return "invalid"; }
        finally { Array.Clear(pixels); }
    }
}
