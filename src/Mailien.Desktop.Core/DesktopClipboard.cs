using System.Diagnostics;
using System.Text;

namespace Mailien.Desktop.Components;

/// <summary>
/// Writes text to the OS clipboard on Linux (Wayland wl-copy / X11 xclip or xsel), macOS (pbcopy), and Windows (clip).
/// </summary>
public static class DesktopClipboard
{
    public static Func<string, (bool Ok, string? Error)>? CopyHandlerOverride { get; set; }

    public static bool TryCopyText(string? text, out string? error) =>
        TryCopyText(text, out error, sensitive: false);

    public static bool TryCopyText(string? text, out string? error, bool sensitive)
    {
        if (string.IsNullOrEmpty(text))
        {
            error = "Nothing to copy.";
            return false;
        }

        if (CopyHandlerOverride is { } testHook)
        {
            var (ok, err) = testHook(text);
            error = err;
            return ok;
        }

        if (OperatingSystem.IsLinux())
        {
            bool hasWayland = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
            bool hasX11 = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"));

            if (hasWayland && TryCopyWayland(text, sensitive, out error))
                return true;

            if (hasX11)
            {
                if (TryRunClipboardTool("xclip", ["-selection", "clipboard"], text, out error))
                    return true;
                if (TryRunClipboardTool("xsel", ["--clipboard", "--input"], text, out error))
                    return true;
            }

            // Last-resort fallback if WAYLAND_DISPLAY wasn't exported into this process yet
            if (!hasWayland && TryCopyWayland(text, sensitive, out error))
                return true;

            error = "No clipboard utility succeeded (tried wl-copy, xclip, xsel).";
            return false;
        }

        if (OperatingSystem.IsMacOS())
            return TryRunClipboardTool("pbcopy", [], text, out error);

        if (OperatingSystem.IsWindows())
            return TryRunClipboardTool("clip.exe", [], text, out error);

        error = "Clipboard copy is not supported on this platform.";
        return false;
    }

    static bool TryCopyWayland(string text, bool sensitive, out string? error)
    {
        if (sensitive && TryRunClipboardTool("wl-copy", ["--sensitive"], text, out error))
            return true;

        return TryRunClipboardTool("wl-copy", [], text, out error);
    }

    static bool TryRunClipboardTool(string fileName, string[] args, string text, out string? error)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardInput = true,
                // Do NOT redirect stdout/stderr: Wayland wl-copy / xclip fork a background
                // selection-owner child that can keep redirected stdout/stderr pipes open.
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                error = $"Failed to launch {fileName}.";
                return false;
            }

            proc.StandardInput.Write(text);
            proc.StandardInput.Flush();
            proc.StandardInput.Close();

            if (!proc.WaitForExit(1500))
            {
                error = null;
                return true;
            }

            if (proc.ExitCode == 0)
            {
                error = null;
                return true;
            }

            error = $"{fileName} exited with code {proc.ExitCode}.";
            return false;
        }
        catch (Exception ex)
        {
            error = $"{fileName}: {ex.Message}";
            return false;
        }
    }
}
