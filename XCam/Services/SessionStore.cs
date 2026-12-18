using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using XCam.Models;

namespace XCam.Services;

internal sealed class SessionStore
{
    private readonly string path;
    public SessionStore(string? filePath = null) => path = filePath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XCam", "session.bin");

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description,
        IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description,
        IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] Transform(byte[] input, bool protect)
    {
        var source = new Blob { Length = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        Blob result = default;
        try
        {
            Marshal.Copy(input, 0, source.Data, input.Length);
            bool success = protect
                ? CryptProtectData(ref source, "XCam Mi account", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out result)
                : CryptUnprotectData(ref source, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out result);
            if (!success) throw new CryptographicException(Marshal.GetLastWin32Error());
            byte[] bytes = new byte[result.Length];
            Marshal.Copy(result.Data, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            // Tokens also exist in managed memory while the bridge uses them.
            Marshal.Copy(new byte[input.Length], 0, source.Data, input.Length);
            Marshal.FreeHGlobal(source.Data);
            if (result.Data != IntPtr.Zero) LocalFree(result.Data);
        }
    }

    public void Save(AccountSession account)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(account);
        try
        {
            byte[] encrypted = Transform(plaintext, true);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, path, true);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public AccountSession? Load()
    {
        if (!File.Exists(path)) return null;
        byte[] plaintext = Transform(File.ReadAllBytes(path), false);
        try { return JsonSerializer.Deserialize<AccountSession>(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public void Delete() { if (File.Exists(path)) File.Delete(path); }
}
