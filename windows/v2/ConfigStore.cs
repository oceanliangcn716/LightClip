using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace LightClip.V2;

internal static class V2ConfigStore
{
    private const int CryptProtectUiForbidden = 0x1;
    private const int MaximumProtectedBytes = 4096;
    private const int MaximumPasswordBytes = 128;
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRunKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string RunValueName = "LightClip";
    private const string LegacyGroupRunValueName = "LightClip.Group";

    public static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LightClip",
        "v2");

    public static readonly string PasswordPath = Path.Combine(Root, "password.dpapi");
    public static readonly string PreferencesPath = Path.Combine(Root, "preferences.json");
    public static readonly string StagingRoot = Path.Combine(Root, "staging");

    internal enum StartupRepairResult
    {
        Registered,
        Removed,
        OsDisabled,
    }

    internal sealed record StartupPreference(bool Enabled, bool ExplicitChoice, bool AutoJoin,
        bool Unavailable = false);

    private sealed record StoredPreferences(bool AutoStart = true, bool ExplicitChoice = false, bool AutoJoin = true);

    public static bool HasPassword => File.Exists(PasswordPath);

    public static StartupPreference LoadStartupPreference()
    {
        try
        {
            StoredPreferences? stored = JsonSerializer.Deserialize<StoredPreferences>(
                File.ReadAllText(PreferencesPath, Encoding.UTF8));
            return stored is null
                ? new StartupPreference(true, false, true)
                : new StartupPreference(stored.AutoStart, stored.ExplicitChoice, stored.AutoJoin);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // First use and 1.0.0 profiles have no preferences file.
            return new StartupPreference(true, false, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new StartupPreference(false, true, false, Unavailable: true);
        }
        catch (JsonException)
        {
            // A malformed/unreadable preference must not silently re-enable a
            // startup item the user may have disabled. Keep the DPAPI password
            // intact and require an explicit tray opt-in to repair startup.
            return new StartupPreference(false, true, false);
        }
    }

    public static void SaveStartupPreference(bool enabled)
    {
        StartupPreference current = LoadStartupPreference();
        SavePreferences(enabled, autoJoin: current.AutoJoin);
    }

    public static void SaveJoinedPreference(bool autoStart)
    {
        SavePreferences(autoStart, autoJoin: true);
    }

    public static void SaveLeftPreference()
    {
        // Forgetting a group should not turn off automatic startup for a future
        // group unless the user explicitly opted out in the tray.
        StartupPreference current = LoadStartupPreference();
        SavePreferences(autoStart: false, autoJoin: false,
            explicitChoice: current.ExplicitChoice && !current.Enabled);
    }

    private static void SavePreferences(bool autoStart, bool autoJoin, bool explicitChoice = true)
    {
        Directory.CreateDirectory(Root);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new StoredPreferences(autoStart, explicitChoice, autoJoin));
        AtomicWrite(PreferencesPath, json);
    }

    public static string? TryLoadPassword(out bool unavailable)
    {
        unavailable = false;
        byte[]? protectedBytes = null;
        byte[]? passwordBytes = null;
        try
        {
            protectedBytes = File.ReadAllBytes(PasswordPath);
            passwordBytes = Unprotect(protectedBytes);
            string password = StrictUtf8.GetString(passwordBytes);
            ValidatePassword(password);
            return password;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch
        {
            unavailable = true;
            return null;
        }
        finally
        {
            if (protectedBytes is not null)
            {
                CryptographicOperations.ZeroMemory(protectedBytes);
            }

            if (passwordBytes is not null)
            {
                CryptographicOperations.ZeroMemory(passwordBytes);
            }
        }
    }

    public static void SavePassword(string password)
    {
        ValidatePassword(password);
        byte[] plaintext = StrictUtf8.GetBytes(password);
        byte[]? protectedBytes = null;
        try
        {
            protectedBytes = Protect(plaintext);
            Directory.CreateDirectory(Root);
            AtomicWrite(PasswordPath, protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (protectedBytes is not null)
            {
                CryptographicOperations.ZeroMemory(protectedBytes);
            }
        }
    }

    public static bool ForgetPassword()
    {
        try
        {
            if (File.Exists(PasswordPath))
            {
                File.Delete(PasswordPath);
            }

            return true;
        }
        catch
        {
            // The caller keeps the joined state in memory; a later retry can remove it.
            return false;
        }
    }

    public static StartupRepairResult EnsureStartup(bool enabled)
    {
        if (enabled && IsOsStartupDisabled())
        {
            // StartupApproved is maintained by Windows/Task Manager. Do not
            // create or rewrite a Run value behind the user's back when Windows
            // has disabled us.
            return StartupRepairResult.OsDisabled;
        }

        using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (key is null)
        {
            throw new InvalidOperationException("Unable to open the current-user startup key.");
        }

        if (!enabled)
        {
            if (IsLightClipBackgroundCommand(key.GetValue(RunValueName) as string))
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            return StartupRepairResult.Removed;
        }

        string executable = Environment.ProcessPath ?? Application.ExecutablePath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException("The current LightClip executable path is unavailable.");
        }

        string expected = $"\"{executable}\" --background";
        string? existing = key.GetValue(RunValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (string.Equals(existing, expected, StringComparison.Ordinal))
        {
            RetireMatchingLegacyGroupEntry(key);
            return StartupRepairResult.Registered;
        }

        key.SetValue(RunValueName, expected, RegistryValueKind.String);
        RetireMatchingLegacyGroupEntry(key);
        return StartupRepairResult.Registered;
    }

    public static bool IsOsStartupDisabled()
    {
        try
        {
            using RegistryKey? approved = Registry.CurrentUser.OpenSubKey(
                StartupApprovedRunKeyPath, writable: false);
            if (approved is null)
            {
                return false;
            }

            if (approved.GetValue(RunValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not byte[] data ||
                data.Length == 0)
            {
                return false;
            }

            // Windows uses an even first byte for an enabled StartupApproved
            // record (02/04/06) and an odd first byte for a user-disabled one
            // (03/05/07). Keep unknown/even values untouched and only honor the
            // explicit disabled bit.
            return (data[0] & 1) != 0;
        }
        catch
        {
            // If the approval key cannot be queried, do not assume that Windows
            // disabled startup; the current-user Run key remains repairable.
            return false;
        }
    }

    private static void RetireMatchingLegacyGroupEntry(RegistryKey runKey)
    {
        string? legacy = runKey.GetValue(LegacyGroupRunValueName, null,
            RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (!IsLightClipBackgroundCommand(legacy))
        {
            return;
        }

        runKey.DeleteValue(LegacyGroupRunValueName, throwOnMissingValue: false);
    }

    private static bool IsLightClipBackgroundCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        command = command.Trim();
        string executable;
        string arguments;
        if (command[0] == '"')
        {
            int endQuote = command.IndexOf('"', 1);
            if (endQuote <= 1) return false;
            executable = command[1..endQuote];
            arguments = command[(endQuote + 1)..].Trim();
        }
        else
        {
            int separator = command.IndexOf(' ');
            if (separator <= 0) return false;
            executable = command[..separator];
            arguments = command[separator..].Trim();
        }

        return string.Equals(Path.GetFileName(executable), "LightClip.exe", StringComparison.OrdinalIgnoreCase)
            && string.Equals(arguments, "--background", StringComparison.OrdinalIgnoreCase);
    }

    public static string CreateStagingDirectory()
    {
        Directory.CreateDirectory(StagingRoot);
        string path = Path.Combine(StagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public static void TryDeleteStagingDirectory(string path)
    {
        if (!IsUnder(path, StagingRoot))
        {
            return;
        }

        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // A staged copy is private to this user and can be removed on a later run.
        }
    }

    public static void SweepStaging(IEnumerable<string>? keep = null)
    {
        try
        {
            if (!Directory.Exists(StagingRoot))
            {
                return;
            }

            HashSet<string> protectedDirectories = (keep ?? Array.Empty<string>())
                .Select(path => Path.GetFullPath(path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string child in Directory.EnumerateDirectories(StagingRoot))
            {
                try
                {
                    if (protectedDirectories.Contains(Path.GetFullPath(child)))
                    {
                        continue;
                    }

                    if (Directory.GetCreationTimeUtc(child) < DateTime.UtcNow - TimeSpan.FromHours(2))
                    {
                        Directory.Delete(child, recursive: true);
                    }
                }
                catch
                {
                    // Keep a busy or locked staging directory for a future sweep.
                }
            }
        }
        catch
        {
            // Staging is an optimization; a missing directory does not block clipboard use.
        }
    }

    public static void ValidatePassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        int byteCount;
        try
        {
            byteCount = StrictUtf8.GetByteCount(password);
        }
        catch (EncoderFallbackException ex)
        {
            throw new InvalidDataException("Password is not valid Unicode.", ex);
        }

        if (byteCount is < 1 or > MaximumPasswordBytes)
        {
            throw new InvalidDataException("Password must be 1-128 UTF-8 bytes.");
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static bool IsUnder(string candidate, string root)
    {
        try
        {
            string fullCandidate = Path.GetFullPath(candidate)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullRoot = Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void AtomicWrite(string destination, ReadOnlySpan<byte> bytes)
    {
        string temporary = destination + ".tmp-" + Environment.ProcessId;
        try
        {
            File.WriteAllBytes(temporary, bytes.ToArray());
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch
            {
                // The temporary contains only a DPAPI-protected blob.
            }
        }
    }

    private static byte[] Protect(ReadOnlySpan<byte> value)
    {
        byte[] input = value.ToArray();
        IntPtr inputPointer = IntPtr.Zero;
        try
        {
            inputPointer = Marshal.AllocHGlobal(input.Length);
            Marshal.Copy(input, 0, inputPointer, input.Length);
            DataBlob inputBlob = new() { cbData = input.Length, pbData = inputPointer };
            if (!CryptProtectData(ref inputBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out DataBlob outputBlob))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            return CopyAndFree(ref outputBlob);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            if (inputPointer != IntPtr.Zero)
            {
                Marshal.Copy(input, 0, inputPointer, input.Length);
                Marshal.FreeHGlobal(inputPointer);
            }
        }
    }

    private static byte[] Unprotect(ReadOnlySpan<byte> value)
    {
        if (value.Length is < 1 or > MaximumProtectedBytes)
        {
            throw new CryptographicException("DPAPI blob length is invalid.");
        }

        byte[] input = value.ToArray();
        IntPtr inputPointer = IntPtr.Zero;
        IntPtr descriptionPointer = IntPtr.Zero;
        try
        {
            inputPointer = Marshal.AllocHGlobal(input.Length);
            Marshal.Copy(input, 0, inputPointer, input.Length);
            DataBlob inputBlob = new() { cbData = input.Length, pbData = inputPointer };
            if (!CryptUnprotectData(ref inputBlob, out descriptionPointer, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, CryptProtectUiForbidden, out DataBlob outputBlob))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            return CopyAndFree(ref outputBlob);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            if (descriptionPointer != IntPtr.Zero)
            {
                LocalFree(descriptionPointer);
            }

            if (inputPointer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPointer);
            }
        }
    }

    private static byte[] CopyAndFree(ref DataBlob blob)
    {
        if (blob.pbData == IntPtr.Zero || blob.cbData is <= 0 or > MaximumProtectedBytes)
        {
            if (blob.pbData != IntPtr.Zero)
            {
                LocalFree(blob.pbData);
            }

            throw new CryptographicException("DPAPI output length is invalid.");
        }

        byte[] output = new byte[blob.cbData];
        try
        {
            Marshal.Copy(blob.pbData, output, 0, output.Length);
            return output;
        }
        finally
        {
            byte[] zeroes = new byte[blob.cbData];
            Marshal.Copy(zeroes, 0, blob.pbData, zeroes.Length);
            LocalFree(blob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        out IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
