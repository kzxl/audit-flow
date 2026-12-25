using System;
using System.Text;
using AuditFlow.Internal;

namespace AuditFlow
{
    /// <summary>
    /// Converts audit entries to RFC 6902 JSON Patch documents and human-readable summaries.
    /// </summary>
    public static class AuditPatchFormatter
    {
        private const int SummaryValueLimit = 64;

        /// <summary>
        /// Builds an RFC 6902 JSON Patch array describing the entry, with RFC 6901 pointer escaping.
        /// Inserts produce <c>add</c> operations, deletes produce <c>remove</c> operations and updates produce
        /// <c>replace</c> operations. Values are emitted as JSON strings (or <c>null</c>).
        /// </summary>
        public static string ToJsonPatch(AuditEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            var sb = new StringBuilder(64 + entry.Changes.Count * 48);
            sb.Append('[');
            bool first = true;
            foreach (var change in entry.Changes)
            {
                if (change == null) continue;
                if (!first) sb.Append(',');
                first = false;

                string op = entry.Action switch
                {
                    AuditAction.Insert => "add",
                    AuditAction.Delete => "remove",
                    _ => "replace"
                };

                sb.Append("{\"op\":\"").Append(op).Append("\",\"path\":");
                AuditJson.WriteString(sb, "/" + AuditJson.EscapePointerToken(change.FieldName ?? string.Empty));
                if (entry.Action != AuditAction.Delete)
                {
                    sb.Append(",\"value\":");
                    AuditJson.WriteString(sb, change.NewValue);
                }
                sb.Append('}');
            }
            sb.Append(']');
            return sb.ToString();
        }

        /// <summary>
        /// Builds a concise single-line summary, for example
        /// <c>Update Product[42] by alice: Name 'A' -&gt; 'B'; Price '10' -&gt; '12'</c>.
        /// </summary>
        public static string ToSummary(AuditEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            var sb = new StringBuilder(128);
            sb.Append(entry.Action).Append(' ').Append(entry.TableName);
            if (!string.IsNullOrEmpty(entry.PrimaryKey)) sb.Append('[').Append(entry.PrimaryKey).Append(']');

            var actor = entry.ActorName ?? entry.ActorId;
            if (!string.IsNullOrEmpty(actor)) sb.Append(" by ").Append(actor);

            if (entry.Changes.Count == 0)
            {
                sb.Append(" (no field changes)");
                return sb.ToString();
            }

            sb.Append(": ");
            bool first = true;
            foreach (var change in entry.Changes)
            {
                if (change == null) continue;
                if (!first) sb.Append("; ");
                first = false;
                sb.Append(change.FieldName);
                switch (entry.Action)
                {
                    case AuditAction.Insert:
                        sb.Append(" = ").Append(Quote(change.NewValue));
                        break;
                    case AuditAction.Delete:
                        sb.Append(" was ").Append(Quote(change.OldValue));
                        break;
                    default:
                        sb.Append(' ').Append(Quote(change.OldValue)).Append(" -> ").Append(Quote(change.NewValue));
                        break;
                }
            }
            return sb.ToString();
        }

        private static string Quote(string? value)
        {
            if (value == null) return "null";
            if (value.Length > SummaryValueLimit) value = AuditValueFormatter.Truncate(value, SummaryValueLimit) + "...";
            return "'" + value.Replace("\r", "\\r").Replace("\n", "\\n") + "'";
        }
    }
}
