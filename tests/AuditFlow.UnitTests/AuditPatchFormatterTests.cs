using System.Collections.Generic;

namespace AuditFlow.UnitTests
{
    public class AuditPatchFormatterTests
    {
        private static AuditEntry Entry(AuditAction action, params FieldChange[] changes) => new AuditEntry
        {
            TableName = "Profiles",
            PrimaryKey = "42",
            Action = action,
            Changes = new List<FieldChange>(changes)
        };

        [Fact]
        public void Update_ProducesReplaceOperations()
        {
            var patch = AuditPatchFormatter.ToJsonPatch(Entry(AuditAction.Update,
                new FieldChange("Name", "A", "B"),
                new FieldChange("Score", "1", null)));

            Assert.Equal("[{\"op\":\"replace\",\"path\":\"/Name\",\"value\":\"B\"},{\"op\":\"replace\",\"path\":\"/Score\",\"value\":null}]", patch);
        }

        [Fact]
        public void Insert_ProducesAdd_Delete_ProducesRemoveWithoutValue()
        {
            Assert.Equal("[{\"op\":\"add\",\"path\":\"/Name\",\"value\":\"A\"}]",
                AuditPatchFormatter.ToJsonPatch(Entry(AuditAction.Insert, new FieldChange("Name", null, "A"))));
            Assert.Equal("[{\"op\":\"remove\",\"path\":\"/Name\"}]",
                AuditPatchFormatter.ToJsonPatch(Entry(AuditAction.Delete, new FieldChange("Name", "A", null))));
            Assert.Equal("[]", AuditPatchFormatter.ToJsonPatch(Entry(AuditAction.Update)));
        }

        [Fact]
        public void Paths_UseRfc6901Escaping_AndValuesAreJsonEscaped()
        {
            var patch = AuditPatchFormatter.ToJsonPatch(Entry(AuditAction.Update,
                new FieldChange("a/b~c", "x", "say \"hi\"\n\\")));

            Assert.Equal("[{\"op\":\"replace\",\"path\":\"/a~1b~0c\",\"value\":\"say \\\"hi\\\"\\n\\\\\"}]", patch);
        }

        [Fact]
        public void Patch_ParsesAsValidJsonArray()
        {
            var patch = AuditPatchFormatter.ToJsonPatch(Entry(AuditAction.Update,
                new FieldChange("Name\"x", "\u0001", "漢字")));

            using var doc = System.Text.Json.JsonDocument.Parse(patch);
            var op = doc.RootElement[0];
            Assert.Equal("/Name\"x", op.GetProperty("path").GetString());
            Assert.Equal("漢字", op.GetProperty("value").GetString());
        }

        [Fact]
        public void Summary_Update_IncludesActorAndTransitions()
        {
            var entry = Entry(AuditAction.Update, new FieldChange("Name", "A", "B"), new FieldChange("Score", null, "12"));
            entry.ActorId = "u1";
            entry.ActorName = "alice";

            Assert.Equal("Update Profiles[42] by alice: Name 'A' -> 'B'; Score null -> '12'", AuditPatchFormatter.ToSummary(entry));
        }

        [Fact]
        public void Summary_InsertDeleteAndEmpty()
        {
            Assert.Equal("Insert Profiles[42]: Name = 'A'", AuditPatchFormatter.ToSummary(Entry(AuditAction.Insert, new FieldChange("Name", null, "A"))));
            Assert.Equal("Delete Profiles[42]: Name was 'A'", AuditPatchFormatter.ToSummary(Entry(AuditAction.Delete, new FieldChange("Name", "A", null))));

            var empty = Entry(AuditAction.Update);
            empty.ActorId = "svc";
            Assert.Equal("Update Profiles[42] by svc (no field changes)", AuditPatchFormatter.ToSummary(empty));
        }

        [Fact]
        public void Summary_TruncatesLongValues_AndEscapesLineBreaks()
        {
            var summary = AuditPatchFormatter.ToSummary(Entry(AuditAction.Insert, new FieldChange("Text", null, new string('a', 100))));
            Assert.EndsWith("'" + new string('a', 64) + "...'", summary);

            var multiline = AuditPatchFormatter.ToSummary(Entry(AuditAction.Insert, new FieldChange("Text", null, "l1\r\nl2")));
            Assert.Contains("'l1\\r\\nl2'", multiline);
        }
    }
}
