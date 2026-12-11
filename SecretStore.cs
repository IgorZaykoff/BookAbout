// Защищает сохранённые секреты средствами Windows DPAPI. При преобразовании управляет памятью, которую
// выделяет системный вызов.

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace BookForm;

// Windows DPAPI: the saved key can only be decrypted by this Windows user.
internal static class SecretStore
{
    private static readonly string FilePath = Path.Combine(
        ResultStore.SettingsFolder, "openai.key");
    private static readonly string GigaChatPath = Path.Combine(Path.GetDirectoryName(FilePath)!, "gigachat.key");
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] Transform(byte[] data, bool protect)
    {
        var input = new Blob { Length = data.Length, Data = Marshal.AllocHGlobal(data.Length) };
        Blob output = default;
        try
        {
            Marshal.Copy(data, 0, input.Data, data.Length);
            bool ok = protect
                ? CryptProtectData(ref input, "BookAbout API key", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            for (int i = 0; i < input.Length; i++) Marshal.WriteByte(input.Data, i, 0);
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero)
            {
                for (int i = 0; i < output.Length; i++) Marshal.WriteByte(output.Data, i, 0);
                LocalFree(output.Data);
            }
        }
    }
    internal static void Save(string key) => SaveProtected(FilePath, key);
    internal static void SaveGigaChat(string key) => SaveProtected(GigaChatPath, key);
    internal static void SaveGateway(Providers.ThesisGateway gateway, string key) => SaveProtected(GatewayPath(gateway), key);

    internal static string LoadGateway(Providers.ThesisGateway gateway)
    {
        string path = GatewayPath(gateway);
        return File.Exists(path) ? LoadProtected(path) : "";
    }

    private static string GatewayPath(Providers.ThesisGateway gateway) =>
        Path.Combine(Path.GetDirectoryName(FilePath)!, gateway.Prefix.TrimEnd('/') + ".key");

    private static void SaveProtected(string path, string key)
    {
        // An empty marker also suppresses the old-version fallback after explicit removal.
        if (string.IsNullOrWhiteSpace(key)) {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path+".tmp",[]);File.Move(path+".tmp",path,true);return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(key.Trim());
        try
        {
            var encrypted = Transform(bytes, true);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path + ".tmp", encrypted);
            File.Move(path + ".tmp", path, true);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }
    internal static string Load()
    {
        string path=File.Exists(FilePath)?FilePath:Path.Combine(Path.GetDirectoryName(FilePath)!,"openai-key.dpapi");
        if(!File.Exists(path)){
            // A launcher may reuse an existing key file without copying its plaintext.
            string? external=Environment.GetEnvironmentVariable("BOOKABOUT_OPENAI_KEY_FILE");
            return !string.IsNullOrWhiteSpace(external)&&File.Exists(external)?File.ReadAllText(external).Trim():"";
        }
        return LoadProtected(path);
    }

    internal static string LoadGigaChat()
    {
        if (File.Exists(GigaChatPath)) return LoadProtected(GigaChatPath);
        return Environment.GetEnvironmentVariable("GIGACHAT_CREDENTIALS")?.Trim() ?? "";
    }

    private static string LoadProtected(string path)
    {
        var encrypted=File.ReadAllBytes(path);if(encrypted.Length==0)return "";
        byte[] bytes = Transform(encrypted, false);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }
    internal static void VerifyEncryption()
    {
        // Synthetic data only. Does not read or replace the user's saved key.
        var sample = Encoding.UTF8.GetBytes("BookAbout-test-data");
        var encrypted = Transform(sample, true);
        if (encrypted.SequenceEqual(sample) || !Transform(encrypted, false).SequenceEqual(sample))
            throw new InvalidOperationException("DPAPI round-trip failed.");
    }
}
