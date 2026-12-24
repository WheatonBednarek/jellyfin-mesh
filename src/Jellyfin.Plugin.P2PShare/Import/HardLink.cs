using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.P2PShare.Import;

/// <summary>
/// Creates hardlinks and probes whether a hardlink is possible.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §5.3: import works by hardlinking the completed cache file into a media folder.
/// Hardlinks cost zero extra space on the same filesystem and — crucially — do not break the
/// cache proxy's URL for any in-flight stream the way a move would.
/// </para>
/// <para>
/// .NET has no managed hardlink API, so this uses the platform calls directly: <c>link(2)</c> on
/// Unix and <c>CreateHardLinkW</c> on Windows.
/// </para>
/// </remarks>
public static class HardLink
{
    /// <summary>
    /// Creates a hardlink at <paramref name="linkPath"/> pointing at <paramref name="existingPath"/>.
    /// </summary>
    /// <param name="linkPath">New path to create.</param>
    /// <param name="existingPath">Existing file to link to.</param>
    /// <returns>True on success.</returns>
    public static bool TryCreate(string linkPath, string existingPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(linkPath);
        ArgumentException.ThrowIfNullOrEmpty(existingPath);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!CreateHardLinkW(linkPath, existingPath, IntPtr.Zero))
                {
                    return false;
                }
            }
            else
            {
                if (Link(existingPath, linkPath) != 0)
                {
                    return false;
                }
            }

            return File.Exists(linkPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Tests whether a hardlink can be created in a destination directory.
    /// </summary>
    /// <param name="sourcePath">Existing source file.</param>
    /// <param name="destinationDirectory">Directory the link would live in.</param>
    /// <returns>True when linking is possible.</returns>
    /// <remarks>
    /// design-decisions §5.3 asks for cross-device detection up front. Comparing <c>st_dev</c> is not
    /// portably available from .NET, and hand-parsing <c>struct stat</c> is architecture
    /// dependent. Creating a throwaway link answers the question exactly, on every platform,
    /// and costs one syscall.
    /// </remarks>
    public static bool CanLinkInto(string sourcePath, string destinationDirectory)
    {
        if (!File.Exists(sourcePath) || !Directory.Exists(destinationDirectory))
        {
            return false;
        }

        var probe = Path.Combine(destinationDirectory, ".p2pshare-linkprobe-" + Guid.NewGuid().ToString("N"));

        try
        {
            return TryCreate(probe, sourcePath);
        }
        finally
        {
            try
            {
                if (File.Exists(probe))
                {
                    File.Delete(probe);
                }
            }
            catch (Exception)
            {
                // A leftover probe file is harmless.
            }
        }
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string existingPath, string newPath);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
