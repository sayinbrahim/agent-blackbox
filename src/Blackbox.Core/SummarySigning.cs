using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Blackbox.Core;

/// <param name="State">valid, invalid (a trusted key, but the content changed), unknown (key not trusted) or unsigned.</param>
/// <param name="Signer">Name of the trusted public key file.</param>
public sealed record SignatureStatus(string State, string? Signer = null);

/// <summary>
/// ECDSA P-256 signatures over evidence summaries, so CI can tell an edited summary from the one a developer's bbx wrote.
/// The private key stays in the user's home; teams commit public keys to .blackbox/keys/. A signature says who vouches for a
/// summary, not that it is true: the key's owner can still sign a false one.
/// </summary>
public static class SummarySigning
{
    public const string KeysDir = "keys";
    public const string KeyPathVariable = "BBX_SIGNING_KEY";
    private const string Algorithm = "ES256";

    public static string PrivateKeyPath() =>
        Environment.GetEnvironmentVariable(KeyPathVariable) is { Length: > 0 } p
            ? p
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bbx", "signing-key.pem");

    /// <summary>Null when there is no key. An unreadable key throws InvalidDataException.</summary>
    public static ECDsa? LoadPrivateKey(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(path));
            key.ExportParameters(includePrivateParameters: true);
            return key;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            key.Dispose();
            throw new InvalidDataException($"cannot read the signing key {path}: {ex.Message}", ex);
        }
    }

    /// <summary>Creates the key if there is none; never replaces one.</summary>
    public static ECDsa LoadOrCreatePrivateKey(string path, out bool created)
    {
        created = false;
        if (LoadPrivateKey(path) is { } existing)
        {
            return existing;
        }
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using var w = new StreamWriter(path, options);
        w.Write(key.ExportPkcs8PrivateKeyPem() + "\n");
        created = true;
        return key;
    }

    public static string KeyId(ECDsa key) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

    public static void Sign(JsonObject summary, ECDsa key)
    {
        summary.Remove("signature");
        var value = key.SignData(CanonicalJson.SerializeToUtf8(summary), HashAlgorithmName.SHA256);
        summary["signature"] = new JsonObject { ["alg"] = Algorithm, ["key"] = KeyId(key), ["value"] = Convert.ToBase64String(value) };
    }

    public static SignatureStatus Check(JsonObject summary, IReadOnlyDictionary<string, string> trusted)
    {
        if (summary["signature"] is null)
        {
            return new("unsigned");
        }
        var s = summary.O("signature");
        foreach (var (name, pem) in trusted)
        {
            using var key = ECDsa.Create();
            try
            {
                key.ImportFromPem(pem);
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                throw new InvalidDataException($"{HookRecorder.DirName}/{KeysDir}/{name}.pub is not a public key: {ex.Message}", ex);
            }
            if (KeyId(key) != s.S("key"))
            {
                continue;
            }
            var content = (JsonObject)summary.DeepClone();
            content.Remove("signature");
            var value = new byte[256];
            var ok = s.S("alg") == Algorithm && Convert.TryFromBase64String(s.S("value") ?? "", value, out var n)
                && key.VerifyData(CanonicalJson.SerializeToUtf8(content), value.AsSpan(0, n), HashAlgorithmName.SHA256);
            return new(ok ? "valid" : "invalid", name);
        }
        return new("unknown");
    }

    /// <summary>Public keys by name. With a commit, the keys as of that commit: a pull request must not be able to bring its own.</summary>
    public static IReadOnlyDictionary<string, string> TrustedKeys(string root, string? commit)
    {
        var dir = $"{HookRecorder.DirName}/{KeysDir}";
        if (commit is null)
        {
            var path = Path.Combine(root, HookRecorder.DirName, KeysDir);
            return Directory.Exists(path)
                ? Directory.GetFiles(path, "*.pub").Order(StringComparer.Ordinal).ToDictionary(f => Path.GetFileNameWithoutExtension(f), File.ReadAllText, StringComparer.Ordinal)
                : new Dictionary<string, string>();
        }
        return Investigator.Git(root, "ls-tree", "--name-only", commit, "--", dir + "/")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(f => f.EndsWith(".pub", StringComparison.Ordinal))
            .ToDictionary(f => Path.GetFileNameWithoutExtension(f), f => Investigator.Git(root, "show", $"{commit}:./{f}"), StringComparer.Ordinal);
    }

    /// <summary>Writes the public key to .blackbox/keys/&lt;name&gt;.pub. Refuses to replace a different key.</summary>
    public static string WritePublicKey(string root, string name, ECDsa key)
    {
        var path = Path.Combine(root, HookRecorder.DirName, KeysDir, SessionStore.SafeId(name) + ".pub");
        var pem = key.ExportSubjectPublicKeyInfoPem() + "\n";
        if (File.Exists(path) && File.ReadAllText(path).ReplaceLineEndings("\n") != pem)
        {
            throw new InvalidDataException($"{path} holds a different key. Use another --name, or remove that file if the key is retired.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, pem, new UTF8Encoding(false));
        return path;
    }
}
