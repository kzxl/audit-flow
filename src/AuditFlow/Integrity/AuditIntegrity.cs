using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace AuditFlow
{
    /// <summary>
    /// Computes the tamper-evidence hash of an audit entry from its canonical form
    /// (see <see cref="AuditCanonicalizer"/>). Implementations must be thread-safe and deterministic.
    /// </summary>
    public interface IAuditIntegritySigner
    {
        /// <summary>Algorithm identifier recorded in <see cref="AuditEntry.HashAlgorithm"/>.</summary>
        string Algorithm { get; }

        /// <summary>Returns the lowercase hexadecimal hash (or keyed signature) of a canonical payload.</summary>
        string ComputeHash(string canonicalPayload);
    }

    /// <summary>
    /// Unkeyed SHA-256 signer. Detects accidental or naive modification; an attacker with write access can
    /// recompute an unkeyed chain, so prefer <see cref="HmacAuditIntegritySigner"/> when the key can be kept
    /// outside the database.
    /// </summary>
    public sealed class Sha256AuditIntegritySigner : IAuditIntegritySigner
    {
        /// <summary>Algorithm identifier: <c>"SHA256"</c>.</summary>
        public const string AlgorithmName = "SHA256";

        /// <summary>Shared instance (the signer is stateless).</summary>
        public static readonly Sha256AuditIntegritySigner Instance = new Sha256AuditIntegritySigner();

        /// <inheritdoc />
        public string Algorithm => AlgorithmName;

        /// <inheritdoc />
        public string ComputeHash(string canonicalPayload)
        {
            if (canonicalPayload == null) throw new ArgumentNullException(nameof(canonicalPayload));
            using (var sha = SHA256.Create())
            {
                return AuditHex.ToLowerHex(sha.ComputeHash(Encoding.UTF8.GetBytes(canonicalPayload)));
            }
        }
    }

    /// <summary>
    /// Keyed HMAC-SHA-256 signer. A chain produced with a secret key cannot be recomputed by someone who can only
    /// modify the stored rows. An optional key identifier is appended to the algorithm name
    /// (<c>"HMACSHA256:{keyId}"</c>) to support key rotation.
    /// </summary>
    public sealed class HmacAuditIntegritySigner : IAuditIntegritySigner
    {
        /// <summary>Base algorithm identifier: <c>"HMACSHA256"</c>.</summary>
        public const string AlgorithmName = "HMACSHA256";

        private readonly byte[] _key;

        /// <summary>Creates the signer.</summary>
        /// <param name="key">Secret key (at least 16 bytes). The array is copied.</param>
        /// <param name="keyId">Optional key identifier recorded with every hash.</param>
        public HmacAuditIntegritySigner(byte[] key, string? keyId = null)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            if (key.Length < 16) throw new ArgumentException("The HMAC key must be at least 16 bytes long.", nameof(key));
            if (keyId != null && (keyId.Length == 0 || keyId.IndexOf(':') >= 0))
                throw new ArgumentException("The key identifier must be non-empty and must not contain ':'.", nameof(keyId));

            _key = (byte[])key.Clone();
            Algorithm = keyId == null ? AlgorithmName : AlgorithmName + ":" + keyId;
        }

        /// <inheritdoc />
        public string Algorithm { get; }

        /// <inheritdoc />
        public string ComputeHash(string canonicalPayload)
        {
            if (canonicalPayload == null) throw new ArgumentNullException(nameof(canonicalPayload));
            using (var hmac = new HMACSHA256(_key))
            {
                return AuditHex.ToLowerHex(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonicalPayload)));
            }
        }
    }

    /// <summary>
    /// Produces the deterministic, culture-invariant canonical form of an <see cref="AuditEntry"/> that integrity
    /// hashes are computed over.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>Every field is length-prefixed (<c>name=length:value</c>), so values containing separators cannot
    /// collide; <c>null</c> is encoded as <c>name=~</c> and is therefore distinct from an empty string
    /// (<c>name=0:</c>).</item>
    /// <item>The timestamp is encoded as UTC ticks (local times are converted to UTC first).</item>
    /// <item>Field changes are sorted ordinally by field name, then old value, new value and mask flag.</item>
    /// <item><see cref="AuditEntry.PrevHash"/> and <see cref="AuditEntry.HashAlgorithm"/> are included;
    /// <see cref="AuditEntry.Id"/> (store-assigned) and <see cref="AuditEntry.EntryHash"/> are excluded.</item>
    /// </list>
    /// </remarks>
    public static class AuditCanonicalizer
    {
        /// <summary>Version marker that prefixes every canonical payload.</summary>
        public const string FormatVersion = "AuditFlow.Canonical.v1";

        /// <summary>Returns the canonical payload of an entry.</summary>
        public static string Canonicalize(AuditEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            var sb = new StringBuilder(256);
            sb.Append(FormatVersion);
            Append(sb, "TableName", entry.TableName);
            Append(sb, "EntityType", entry.EntityType);
            Append(sb, "PrimaryKey", entry.PrimaryKey);
            Append(sb, "Action", ((int)entry.Action).ToString(CultureInfo.InvariantCulture));
            Append(sb, "ActorId", entry.ActorId);
            Append(sb, "ActorName", entry.ActorName);
            Append(sb, "TenantId", entry.TenantId);
            Append(sb, "CorrelationId", entry.CorrelationId);
            Append(sb, "AuditReason", entry.AuditReason);
            Append(sb, "MetadataJson", entry.MetadataJson);
            Append(sb, "TimestampUtcTicks", ToUtc(entry.TimestampUtc).Ticks.ToString(CultureInfo.InvariantCulture));
            Append(sb, "PrevHash", entry.PrevHash);
            Append(sb, "HashAlgorithm", entry.HashAlgorithm);

            var changes = entry.Changes
                .Where(c => c != null)
                .OrderBy(c => c.FieldName, StringComparer.Ordinal)
                .ThenBy(c => c.OldValue, StringComparer.Ordinal)
                .ThenBy(c => c.NewValue, StringComparer.Ordinal)
                .ThenBy(c => c.IsMasked)
                .ToList();

            Append(sb, "ChangeCount", changes.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var change in changes)
            {
                Append(sb, "Field", change.FieldName);
                Append(sb, "Old", change.OldValue);
                Append(sb, "New", change.NewValue);
                Append(sb, "Masked", change.IsMasked ? "1" : "0");
            }
            return sb.ToString();
        }

        private static void Append(StringBuilder sb, string name, string? value)
        {
            sb.Append('\n').Append(name).Append('=');
            if (value == null)
            {
                sb.Append('~');
                return;
            }
            sb.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        }

        private static DateTime ToUtc(DateTime value)
        {
            return value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// Helpers that seal entries into an integrity chain.
    /// </summary>
    public static class AuditIntegrity
    {
        /// <summary>
        /// Sets <see cref="AuditEntry.PrevHash"/> and <see cref="AuditEntry.HashAlgorithm"/>, then computes and assigns
        /// <see cref="AuditEntry.EntryHash"/>. Any field change made after sealing invalidates the hash.
        /// </summary>
        /// <returns>The new <see cref="AuditEntry.EntryHash"/>, which becomes the previous hash of the next entry.</returns>
        public static string Seal(AuditEntry entry, string? previousHash, IAuditIntegritySigner signer)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (signer == null) throw new ArgumentNullException(nameof(signer));

            entry.PrevHash = previousHash;
            entry.HashAlgorithm = signer.Algorithm;
            var hash = ComputeEntryHash(entry, signer);
            entry.EntryHash = hash;
            return hash;
        }

        /// <summary>Recomputes the hash of an entry as currently populated (ignores the stored <see cref="AuditEntry.EntryHash"/>).</summary>
        public static string ComputeEntryHash(AuditEntry entry, IAuditIntegritySigner signer)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (signer == null) throw new ArgumentNullException(nameof(signer));
            return signer.ComputeHash(AuditCanonicalizer.Canonicalize(entry));
        }
    }

    internal static class AuditHex
    {
        private const string Digits = "0123456789abcdef";

        public static string ToLowerHex(byte[] bytes)
        {
            var chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                chars[i * 2] = Digits[bytes[i] >> 4];
                chars[i * 2 + 1] = Digits[bytes[i] & 0xF];
            }
            return new string(chars);
        }
    }
}
