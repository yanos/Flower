using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Flower.Services;

// Server-side counterpart to DeviceSigningKey - verifies a signed sync
// request against a specific caller's public key (see
// SignedRequestCanonicalizer for the shared canonical form both sides
// build). Pure/stateless except for the caller-owned NonceReplayGuard
// passed in (Flower.Server holds one, in DI).
public static class SignatureVerifier
{
    public static readonly TimeSpan ClockSkewWindow = TimeSpan.FromSeconds(60);

    public static bool Verify(
        string method, string absolutePath, IEnumerable<(string Key, string Value)> query, byte[] body,
        string? timestamp, string? nonce, string? signatureBase64, string? publicKeyBase64,
        DateTimeOffset now, NonceReplayGuard replayGuard, string fingerprint) =>
        Check(method, absolutePath, query, body, timestamp, nonce, signatureBase64, publicKeyBase64,
            now, replayGuard, fingerprint) == SignatureCheck.Valid;

    // The same check, saying which part failed - the reason a refusal names
    // (see FlowerProblem). The order is the order of the checks, so a stale
    // request is reported as stale before anything else is said about it.
    public static SignatureCheck Check(
        string method, string absolutePath, IEnumerable<(string Key, string Value)> query, byte[] body,
        string? timestamp, string? nonce, string? signatureBase64, string? publicKeyBase64,
        DateTimeOffset now, NonceReplayGuard replayGuard, string fingerprint)
    {
        if (string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(nonce) ||
            string.IsNullOrEmpty(signatureBase64) || string.IsNullOrEmpty(publicKeyBase64))
            return SignatureCheck.Invalid;

        if (!long.TryParse(timestamp, out var unixSeconds))
            return SignatureCheck.Invalid;
        var requestTime = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        if ((now - requestTime).Duration() > ClockSkewWindow)
            return SignatureCheck.Stale;

        // Both become a key in the replay guard below, and both are fixed-width
        // on the honest path, so anything longer is not a real request and
        // must not cost this server memory - see NonceReplayGuard.
        if (fingerprint.Length > NonceReplayGuard.MaxFingerprintLength ||
            nonce.Length > NonceReplayGuard.MaxNonceLength)
            return SignatureCheck.Invalid;

        if (!TryParsePublicKey(publicKeyBase64, out var point))
            return SignatureCheck.Invalid;

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(signatureBase64);
        }
        catch (FormatException)
        {
            return SignatureCheck.Invalid;
        }

        using var ecdsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = point });
        var toVerify = SignedRequestCanonicalizer.Build(method, absolutePath, query, body, timestamp, nonce);
        if (!ecdsa.VerifyData(toVerify, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            return SignatureCheck.Invalid;

        // /info must authenticate before choosing a budget, so strangers can
        // reach this check even after spending their anonymous allowance.
        // Only a valid signature may add state to the replay guard. The atomic
        // insertion still lets exactly one concurrent copy of a request pass.
        return replayGuard.TryRecord(fingerprint, nonce, now)
            ? SignatureCheck.Valid
            : SignatureCheck.Replayed;
    }

    // Also used by the pair-redeem route to check
    // "fingerprint == hash(offered public key)" before trusting a self-signed
    // proof-of-possession request.
    public static bool TryParsePublicKey(string publicKeyBase64, out ECPoint point)
    {
        point = default;
        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(publicKeyBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        if (raw.Length != 65 || raw[0] != 0x04)
            return false;

        point = new ECPoint { X = raw[1..33], Y = raw[33..65] };
        return true;
    }
}

// Why a signature did not verify, for the refusal to say so.
public enum SignatureCheck
{
    Valid,
    // Missing, malformed, or simply not this key's signature.
    Invalid,
    // The timestamp is outside ClockSkewWindow - usually a clock, sometimes a
    // request delivered long after it was signed by a device that slept.
    Stale,
    // The nonce has been seen.
    Replayed,
}
