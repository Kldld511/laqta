using System.Security.Cryptography;
using System.Text;

namespace Laqta.Core;

/// <summary>
/// The developer's signature on updates. The private key is not in this repository or on GitHub, so somebody who gets into the
/// GitHub account still cannot send an update to anyone: Laqta refuses a file without this signature.
/// </summary>
public static class Publisher
{
    /// <summary>Accepted public keys (RSA-3072 modulus, exponent 65537).</summary>
    private static readonly string?[] Keys =
    {
#if TESTKEY
        Environment.GetEnvironmentVariable("LAQTA_TEST_KEY"), // test builds only
#else
        "@PUBLIC-KEY@",
#endif
    };

    public static bool Signed(string app, Version version, string file, string sha256, string signature) =>
        Keys.Any(k => Check(k, app, version, file, sha256, signature));

    /// <summary>
    /// The signed text names the app, the version and the file as well as the checksum, so the file of another app,
    /// or an old version under a new number, does not pass.
    /// </summary>
    public static bool Check(string? key, string app, Version version, string file, string sha256, string signature)
    {
        try
        {
            var text = $"kldld-update-v1\n{app}\n{version.ToString(3)}\n{file}\n{sha256.ToLowerInvariant()}\n";
            using var rsa = RSA.Create(new RSAParameters { Modulus = Convert.FromBase64String(key ?? ""), Exponent = [1, 0, 1] });
            return rsa.KeySize >= 3072
                && rsa.VerifyData(Encoding.ASCII.GetBytes(text), Convert.FromBase64String(signature.Trim()), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException) { return false; }
    }
}
