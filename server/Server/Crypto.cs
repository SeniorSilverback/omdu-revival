// RSA (key exchange) and AES (everything after) exactly as the Dashboard's RDBSocket does it.
using System;
using System.IO;
using System.Security.Cryptography;

namespace OMDU.Server;

public static class Crypto
{
    private static RSA _rsa;

    public static void LoadPrivateKey(string pem)
    {
        _rsa = RSA.Create();
        _rsa.ImportFromPem(pem);
    }

    // Client: RSACryptoServiceProvider.Encrypt(bytes, fOAEP: false) then Base64.
    public static byte[] RsaDecrypt(string base64) =>
        _rsa.Decrypt(Convert.FromBase64String(base64), RSAEncryptionPadding.Pkcs1);

    // Client: AesManaged defaults = CBC + PKCS7, same key and IV for every packet.
    public static byte[] AesEncrypt(byte[] data, byte[] key, byte[] iv)
    {
        using Aes aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(data, iv, PaddingMode.PKCS7);
    }

    public static byte[] AesDecrypt(byte[] data, byte[] key, byte[] iv)
    {
        using Aes aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(data, iv, PaddingMode.PKCS7);
    }
}
