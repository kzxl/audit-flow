using System;
using System.Collections.Generic;

namespace AuditFlow
{
    /// <summary>
    /// Outcome of <see cref="AuditChainVerifier.Verify(IEnumerable{AuditEntry}, IAuditIntegritySigner)"/>.
    /// </summary>
    public sealed class AuditChainVerificationResult
    {
        internal AuditChainVerificationResult(bool isValid, int verifiedCount, int? failedIndex, long? failedEntryId, string? failureReason)
        {
            IsValid = isValid;
            VerifiedCount = verifiedCount;
            FailedIndex = failedIndex;
            FailedEntryId = failedEntryId;
            FailureReason = failureReason;
        }

        /// <summary><c>true</c> when every entry hash matches its content and every link matches its predecessor.</summary>
        public bool IsValid { get; }

        /// <summary>Number of entries verified successfully before the first failure (or in total when valid).</summary>
        public int VerifiedCount { get; }

        /// <summary>Zero-based position of the first invalid entry, or <c>null</c> when valid.</summary>
        public int? FailedIndex { get; }

        /// <summary><see cref="AuditEntry.Id"/> of the first invalid entry, or <c>null</c> when valid.</summary>
        public long? FailedEntryId { get; }

        /// <summary>Human-readable reason of the first failure, or <c>null</c> when valid.</summary>
        public string? FailureReason { get; }
    }

    /// <summary>
    /// Verifies tamper-evidence chains produced by <see cref="ChainedAuditStore"/> (or any writer that uses
    /// <see cref="AuditIntegrity.Seal"/>).
    /// </summary>
    public static class AuditChainVerifier
    {
        /// <summary>
        /// Verifies one chain (one stream, for example one tenant). Entries must be supplied in write order
        /// (oldest first, typically ordered by <see cref="AuditEntry.Id"/> ascending). The first entry's
        /// <see cref="AuditEntry.PrevHash"/> is accepted as the anchor, so a contiguous segment of a longer chain can
        /// be verified.
        /// </summary>
        public static AuditChainVerificationResult Verify(IEnumerable<AuditEntry> entries, IAuditIntegritySigner signer)
        {
            return VerifyCore(entries, signer, checkAnchor: false, anchorHash: null);
        }

        /// <summary>
        /// Verifies one chain and additionally requires the first entry's <see cref="AuditEntry.PrevHash"/> to equal
        /// <paramref name="anchorHash"/> (<c>null</c> requires the chain to start at its genesis entry).
        /// </summary>
        public static AuditChainVerificationResult Verify(IEnumerable<AuditEntry> entries, IAuditIntegritySigner signer, string? anchorHash)
        {
            return VerifyCore(entries, signer, checkAnchor: true, anchorHash: anchorHash);
        }

        private static AuditChainVerificationResult VerifyCore(IEnumerable<AuditEntry> entries, IAuditIntegritySigner signer, bool checkAnchor, string? anchorHash)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            if (signer == null) throw new ArgumentNullException(nameof(signer));

            int index = 0;
            string? previous = null;
            foreach (var entry in entries)
            {
                if (entry == null)
                    return Fail(index, null, "Entry is null.");
                if (!string.Equals(entry.HashAlgorithm, signer.Algorithm, StringComparison.Ordinal))
                    return Fail(index, entry.Id, "Algorithm mismatch: expected '" + signer.Algorithm + "' but found '" + (entry.HashAlgorithm ?? "null") + "'.");
                if (string.IsNullOrEmpty(entry.EntryHash))
                    return Fail(index, entry.Id, "Entry hash is missing.");

                if (index == 0)
                {
                    if (checkAnchor && !HashEquals(entry.PrevHash, anchorHash))
                        return Fail(index, entry.Id, "Chain anchor mismatch: the first entry does not link to the expected previous hash.");
                }
                else if (!HashEquals(entry.PrevHash, previous))
                {
                    return Fail(index, entry.Id, "Chain link broken: an entry was removed, inserted or reordered before this entry.");
                }

                // EntryHash is excluded from the canonical form, so the entry can be hashed as stored.
                var expected = AuditIntegrity.ComputeEntryHash(entry, signer);
                if (!HashEquals(entry.EntryHash, expected))
                    return Fail(index, entry.Id, "Entry hash mismatch: the entry content was modified.");

                previous = entry.EntryHash;
                index++;
            }

            return new AuditChainVerificationResult(true, index, null, null, null);

            AuditChainVerificationResult Fail(int at, long? id, string reason)
            {
                return new AuditChainVerificationResult(false, at, at, id, reason);
            }
        }

        private static bool HashEquals(string? left, string? right)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }
}
