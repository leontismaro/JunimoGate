using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using System.Text.Json;

namespace JunimoGate.Android;

internal sealed record DavCredentials(string Address, string User, string Password, string Folder)
{
    private const string Alias = "JunimoGate.WebDAV.v1";

    private static IKey Key()
    {
        using var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        if (store.GetKey(Alias, null) is { } key) return key;
        using var generator = KeyGenerator.GetInstance("AES", "AndroidKeyStore")!;
        using var spec = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes("GCM")!.SetEncryptionPaddings("NoPadding")!.Build();
        generator.Init(spec);
        return generator.GenerateKey()!;
    }

    public void Save(ISharedPreferences prefs)
    {
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        using var key = Key();
        cipher.Init(CipherMode.EncryptMode, key);
        var data = cipher.DoFinal(JsonSerializer.SerializeToUtf8Bytes(this))!;
        var iv = cipher.GetIV()!;
        if (iv.Length != 12) throw new InvalidDataException();
        prefs.Edit()!.PutString("connection", Convert.ToBase64String([.. iv, .. data]))!.Apply();
    }

    public static DavCredentials? Load(ISharedPreferences prefs)
    {
        if (prefs.GetString("connection", null) is not { } value) return null;
        var data = Convert.FromBase64String(value);
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        using var key = Key();
        using var spec = new GCMParameterSpec(128, data[..12]);
        cipher.Init(CipherMode.DecryptMode, key, spec);
        return JsonSerializer.Deserialize<DavCredentials>(cipher.DoFinal(data[12..])!);
    }
}
