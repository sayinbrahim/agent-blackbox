using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Blackbox.Core;
using Blackbox.Tests.Shared;

namespace Blackbox.Core.Tests;

public class SummarySigningTests
{
    private static readonly BlackboxConfig Required = new() { CheckRules = new() { ["signature"] = "fail", ["requirement"] = "off" } };

    private static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    // A repo whose base commit trusts `trusted`; the branch has one session, its summary signed with `signer`, and no raw log (as in CI).
    private static (TempProject P, string Base, string Summary) Ci(ECDsa? trusted, ECDsa? signer)
    {
        var p = new TempProject();
        p.GitInit();
        Directory.CreateDirectory(p.Path(".blackbox", "sessions"));
        File.WriteAllText(p.Path("README.md"), "demo\n");
        if (trusted is not null)
        {
            SummarySigning.WritePublicKey(p.Root, "dev", trusted);
        }
        p.Git("add", "-A");
        p.Git("commit", "-q", "-m", "base");
        var b = Investigator.Git(p.Root, "rev-parse", "HEAD").Trim();
        new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x").Test().Stop();
        Summaries.Write(p.Root, SessionLog.LoadAll(p.Root).Single(), new BlackboxConfig(), signer);
        Directory.Delete(p.Path(".blackbox", "sessions"), recursive: true);
        p.Git("add", "-A");
        p.Git("commit", "-q", "-m", "change");
        return (p, b, p.Path(".blackbox", "summaries", "sess-0001.json"));
    }

    private static CheckReport Run(TempProject p, string b, BlackboxConfig? c = null) => Checker.Run(p.Root, c ?? Required, new CheckOptions(b));

    [Fact]
    public void SignedByATrustedKey_Passes()
    {
        using var key = NewKey();
        var (p, b, _) = Ci(key, key);
        using var __ = p;
        Assert.Empty(Run(p, b).Findings);
    }

    [Fact]
    public void EditedAfterSigning_FailsIntegrity_EvenWithTheRuleOff()
    {
        using var key = NewKey();
        var (p, b, path) = Ci(key, key);
        using var _ = p;
        var s = JsonNode.Parse(File.ReadAllText(path))!;
        s["tests"]![0]!["counts"]!["p"] = 999;
        File.WriteAllText(path, s.ToJsonString());

        var f = Assert.Single(Run(p, b, new BlackboxConfig { CheckRules = new() { ["requirement"] = "off" } }).Findings);
        Assert.Equal(("integrity", "fail"), (f.Rule, f.Level));
    }

    [Fact]
    public void Unsigned_FailsTheRule_ButIsFineByDefault()
    {
        using var key = NewKey();
        var (p, b, _) = Ci(key, null);
        using var __ = p;
        Assert.Equal("signature", Assert.Single(Run(p, b).Findings).Rule);
        Assert.Empty(Run(p, b, new BlackboxConfig { CheckRules = new() { ["requirement"] = "off" } }).Findings);
    }

    [Fact]
    public void AKeyAddedInTheSameChange_IsNotTrusted()
    {
        using var attacker = NewKey();
        using var key = NewKey();
        var (p, b, _) = Ci(key, attacker);
        using var __ = p;
        SummarySigning.WritePublicKey(p.Root, "attacker", attacker);
        p.Git("add", "-A");
        p.Git("commit", "-q", "-m", "bring my own key");

        var f = Assert.Single(Run(p, b).Findings);
        Assert.Equal(("signature", "fail"), (f.Rule, f.Level));
    }

    // Raw logs are checked by their hash chain, which anyone can compute: a committed one must not get around the rule.
    [Fact]
    public void ACommittedRawLog_NeedsASignedSummaryThatCoversAllOfIt()
    {
        using var key = NewKey();
        var (p, b, path) = Ci(key, key);
        using var _ = p;
        File.Delete(path);
        var s = new SessionBuilder(p).Start().Prompt("go").Edit("src/A.cs", "x").Test().Stop();
        Assert.Empty(Run(p, b).Findings); // a developer's own log, not in git

        p.Git("add", "-A", "-f");
        p.Git("commit", "-q", "-m", "forged log");
        Assert.Equal("signature", Assert.Single(Run(p, b).Findings).Rule);

        Summaries.Write(p.Root, SessionLog.LoadAll(p.Root).Single(), new BlackboxConfig(), key);
        Assert.Empty(Run(p, b).Findings);

        s.Test(); // appended after signing
        Assert.Equal("signature", Assert.Single(Run(p, b).Findings).Rule);
    }

    [Theory]
    [InlineData("""{ "alg": "none", "key": "KEY", "value": "" }""")]
    [InlineData("""{ "alg": "ES256", "key": "KEY", "value": "not base64!" }""")]
    [InlineData("""{ "alg": "ES256", "key": "KEY" }""")]
    public void AMalformedSignature_IsInvalid_NotACrash(string signature)
    {
        using var key = NewKey();
        var trusted = new Dictionary<string, string> { ["dev"] = key.ExportSubjectPublicKeyInfoPem() };
        var s = new JsonObject { ["session"] = "s1", ["signature"] = JsonNode.Parse(signature.Replace("KEY", SummarySigning.KeyId(key))) };
        Assert.Equal("invalid", SummarySigning.Check(s, trusted).State);
        s["signature"] = "text";
        Assert.Equal("unknown", SummarySigning.Check(s, trusted).State);
    }

    [Fact]
    public void Keys_AreNeverReplaced()
    {
        using var p = new TempProject();
        var path = p.Path("home", "key.pem");
        using var first = SummarySigning.LoadOrCreatePrivateKey(path, out var created);
        using var second = SummarySigning.LoadOrCreatePrivateKey(path, out var again);
        Assert.Equal((true, false, SummarySigning.KeyId(first)), (created, again, SummarySigning.KeyId(second)));

        SummarySigning.WritePublicKey(p.Root, "dev", first);
        SummarySigning.WritePublicKey(p.Root, "dev", first);
        using var other = NewKey();
        Assert.Throws<InvalidDataException>(() => SummarySigning.WritePublicKey(p.Root, "dev", other));

        File.WriteAllText(path, "garbage");
        Assert.Throws<InvalidDataException>(() => SummarySigning.LoadPrivateKey(path));
    }
}
