using System.Collections.Generic;
using System.Text;
using AuditFlow.Internal;

namespace AuditFlow.UnitTests
{
    public class AuditJsonTests
    {
        private static string Write(string? value)
        {
            var sb = new StringBuilder();
            AuditJson.WriteString(sb, value);
            return sb.ToString();
        }

        [Fact]
        public void WriteString_EscapesQuotesAndBackslashes()
        {
            Assert.Equal("\"a\\\"b\\\\c\"", Write("a\"b\\c"));
            Assert.Equal("null", Write(null));
            Assert.Equal("\"\"", Write(string.Empty));
        }

        [Fact]
        public void WriteString_EscapesControlCharacters()
        {
            Assert.Equal("\"\\n\\r\\t\\b\\f\\u0001\\u001F\\u007F\"", Write("\n\r\t\b\f\u0001\u001F\u007F"));
        }

        [Fact]
        public void WriteString_KeepsUnicode_EscapesLineSeparatorsAndLoneSurrogates()
        {
            Assert.Equal("\"héllo 漢字 😀\"", Write("héllo 漢字 😀"));
            Assert.Equal("\"\\u2028\\u2029\"", Write("\u2028\u2029"));
            Assert.Equal("\"x\\uD800y\\uDC00\"", Write("x\uD800y\uDC00"));
        }

        [Fact]
        public void ChangesJson_RoundTrips_TrickyValues()
        {
            var changes = new List<FieldChange>
            {
                new FieldChange("Quote\"Name", "back\\slash", "line\nbreak\ttab"),
                new FieldChange("Unicode", "漢字 😀 é", "\u0000\u0007\u2028"),
                new FieldChange("Nulls", null, null),
                new FieldChange("Secret", "***", "***", isMasked: true)
            };

            var json = AuditEntry.BuildChangesJson(changes);
            Assert.True(AuditEntry.TryParseChangesJson(json, out var parsed));

            Assert.Equal(changes.Count, parsed.Count);
            for (int i = 0; i < changes.Count; i++)
            {
                Assert.Equal(changes[i].FieldName, parsed[i].FieldName);
                Assert.Equal(changes[i].OldValue, parsed[i].OldValue);
                Assert.Equal(changes[i].NewValue, parsed[i].NewValue);
                Assert.Equal(changes[i].IsMasked, parsed[i].IsMasked);
            }
        }

        [Fact]
        public void ChangesJson_Format_IsCompactAndStable()
        {
            var json = AuditEntry.BuildChangesJson(new[]
            {
                new FieldChange("Name", "a", "b"),
                new FieldChange("Secret", "***", "***", true)
            });

            Assert.Equal("[{\"Field\":\"Name\",\"Old\":\"a\",\"New\":\"b\"},{\"Field\":\"Secret\",\"Old\":\"***\",\"New\":\"***\",\"Masked\":true}]", json);
            Assert.Equal("[]", AuditEntry.BuildChangesJson(null));
        }

        [Fact]
        public void TryParse_SkipsUnknownNestedStructures_AndStringifiesScalars()
        {
            const string json = "[ { \"Field\" : \"A\", \"Extra\": {\"x\":[1,{\"y\":null}],\"z\":\"w\"}, \"Old\": 12.5e1, \"New\": true, \"Masked\": null } ]";

            Assert.True(AuditEntry.TryParseChangesJson(json, out var parsed));
            var change = Assert.Single(parsed);
            Assert.Equal("A", change.FieldName);
            Assert.Equal("12.5e1", change.OldValue);
            Assert.Equal("true", change.NewValue);
            Assert.False(change.IsMasked);
        }

        [Fact]
        public void TryParse_DecodesEscapes()
        {
            const string json = "[{\"Field\":\"F\",\"Old\":\"\\u00e9\\/\\\"\",\"New\":\"\\uD83D\\uDE00\"}]";

            Assert.True(AuditEntry.TryParseChangesJson(json, out var parsed));
            Assert.Equal("é/\"", parsed[0].OldValue);
            Assert.Equal("😀", parsed[0].NewValue);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("{}")]
        [InlineData("[{\"Field\":\"A\"}")]
        [InlineData("[{\"Field\":\"A\"}] trailing")]
        [InlineData("[{\"Field\":\"bad\\q\"}]")]
        [InlineData("[{\"Field\":\"raw\ncontrol\"}]")]
        public void TryParse_RejectsMalformedPayloads(string? json)
        {
            Assert.False(AuditEntry.TryParseChangesJson(json, out var parsed));
            Assert.Empty(parsed);
        }

        [Fact]
        public void ChangesJson_ExplicitValueOverrides_UntilChangesReassigned()
        {
            var entry = new AuditEntry { Changes = new List<FieldChange> { new FieldChange("A", "1", "2") } };
            Assert.Contains("\"Field\":\"A\"", entry.ChangesJson);

            entry.ChangesJson = "[\"stored\"]";
            Assert.Equal("[\"stored\"]", entry.ChangesJson);

            entry.Changes = new List<FieldChange> { new FieldChange("B", null, "x") };
            Assert.Contains("\"Field\":\"B\"", entry.ChangesJson);

            entry.Changes = null!;
            Assert.Empty(entry.Changes);
            Assert.Equal("[]", entry.ChangesJson);
        }

        [Theory]
        [InlineData("plain", "plain")]
        [InlineData("a/b", "a~1b")]
        [InlineData("a~b", "a~0b")]
        [InlineData("~1", "~01")]
        [InlineData("/~", "~1~0")]
        public void EscapePointerToken_FollowsRfc6901(string token, string expected)
        {
            Assert.Equal(expected, AuditJson.EscapePointerToken(token));
        }
    }
}
