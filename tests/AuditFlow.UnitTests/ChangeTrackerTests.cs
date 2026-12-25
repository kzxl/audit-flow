using System;
using System.Linq;
using AuditFlow.UnitTests.Infrastructure;

namespace AuditFlow.UnitTests
{
    public class ChangeTrackerTests
    {
        private static Profile NewProfile() => new Profile
        {
            Id = 42,
            DisplayName = "Alpha",
            Score = 10.5m,
            Code = "A-1",
            InternalNote = "note",
            Secret = "s3cret",
            Token = "tok"
        };

        private static TypeMatrix NewMatrix() => new TypeMatrix
        {
            Id = 1,
            LongValue = 5,
            Flag = true,
            Ratio = 0.25,
            Amount = 10.0m,
            Uid = Guid.Parse("11111111-2222-3333-4444-555555555555"),
            When = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc),
            WhenOffset = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero),
            Status = RecordStatus.Draft,
            Payload = new byte[] { 1, 2, 3 },
            OptionalNumber = null,
            OptionalDate = null,
            Duration = TimeSpan.FromMinutes(90),
            Text = "x"
        };

        [Fact]
        public void Insert_RecordsInitialValues_WithTableAndKey()
        {
            var entry = ChangeTracker.CreateInsert(NewProfile())!;

            Assert.Equal(AuditAction.Insert, entry.Action);
            Assert.Equal("Profiles", entry.TableName);
            Assert.Equal("42", entry.PrimaryKey);
            Assert.Equal(typeof(Profile).FullName, entry.EntityType);
            var name = entry.Changes.Single(c => c.FieldName == "DisplayName");
            Assert.Null(name.OldValue);
            Assert.Equal("Alpha", name.NewValue);
        }

        [Fact]
        public void Delete_RecordsFinalValues()
        {
            var entry = ChangeTracker.CreateDelete(NewProfile())!;

            Assert.Equal(AuditAction.Delete, entry.Action);
            var score = entry.Changes.Single(c => c.FieldName == "Score");
            Assert.Equal("10.5", score.OldValue);
            Assert.Null(score.NewValue);
        }

        [Fact]
        public void DetectChanges_NullOriginal_ProducesInsert_NullModified_ProducesDelete()
        {
            Assert.Equal(AuditAction.Insert, ChangeTracker.DetectChanges<Profile>(null, NewProfile())!.Action);
            Assert.Equal(AuditAction.Delete, ChangeTracker.DetectChanges<Profile>(NewProfile(), null)!.Action);
            Assert.Null(ChangeTracker.DetectChanges<Profile>(null, null));
        }

        [Fact]
        public void Update_RecordsOnlyChangedFields()
        {
            var original = NewProfile();
            var modified = original.Clone();
            modified.DisplayName = "Beta";

            var entry = ChangeTracker.DetectChanges(original, modified)!;

            Assert.Equal(AuditAction.Update, entry.Action);
            var change = Assert.Single(entry.Changes);
            Assert.Equal("DisplayName", change.FieldName);
            Assert.Equal("Alpha", change.OldValue);
            Assert.Equal("Beta", change.NewValue);
            Assert.False(change.IsMasked);
        }

        [Fact]
        public void Update_UnchangedInstances_ReturnsNull()
        {
            var original = NewProfile();
            Assert.Null(ChangeTracker.DetectChanges(original, original.Clone()));
        }

        [Fact]
        public void AuditIgnore_PropertyNeverRecorded()
        {
            var original = NewProfile();
            var modified = original.Clone();
            modified.InternalNote = "changed";

            Assert.Null(ChangeTracker.DetectChanges(original, modified));
            Assert.DoesNotContain(ChangeTracker.CreateInsert(original)!.Changes, c => c.FieldName == "InternalNote");
            Assert.Null(AuditTypeMetadata.Get<Profile>().GetProperty("InternalNote"));
        }

        [Fact]
        public void AuditMask_MasksBeforeAndAfter_ButDetectsRawChange()
        {
            var original = NewProfile();
            var modified = original.Clone();
            modified.Secret = "other";
            modified.Token = "tok2";

            var entry = ChangeTracker.DetectChanges(original, modified)!;

            var secret = entry.Changes.Single(c => c.FieldName == "Secret");
            Assert.Equal("***", secret.OldValue);
            Assert.Equal("***", secret.NewValue);
            Assert.True(secret.IsMasked);

            var token = entry.Changes.Single(c => c.FieldName == "Token");
            Assert.Equal("[hidden]", token.OldValue);
            Assert.Equal("[hidden]", token.NewValue);
            Assert.DoesNotContain("s3cret", entry.ChangesJson);
            Assert.DoesNotContain("other", entry.ChangesJson);
        }

        [Fact]
        public void AuditMask_OnInsert_MasksNewValue_AndOmitBehaviorSkipsField()
        {
            var insert = ChangeTracker.CreateInsert(NewProfile())!;
            var secret = insert.Changes.Single(c => c.FieldName == "Secret");
            Assert.Null(secret.OldValue);
            Assert.Equal("***", secret.NewValue);

            var options = new AuditOptions { MaskBehavior = AuditMaskBehavior.Omit, DefaultMaskValue = "####" };
            var omitted = ChangeTracker.CreateInsert(NewProfile(), options)!;
            Assert.DoesNotContain(omitted.Changes, c => c.IsMasked);
        }

        [Fact]
        public void AuditMask_CustomDefaultMaskValue_IsApplied()
        {
            var original = NewProfile();
            var modified = original.Clone();
            modified.Secret = "next";

            var entry = ChangeTracker.DetectChanges(original, modified, new AuditOptions { DefaultMaskValue = "<redacted>" })!;

            Assert.Equal("<redacted>", entry.Changes.Single().NewValue);
        }

        [Fact]
        public void AuditColumn_OverridesRecordedFieldName()
        {
            var original = NewProfile();
            var modified = original.Clone();
            modified.Code = "B-2";

            var change = Assert.Single(ChangeTracker.DetectChanges(original, modified)!.Changes);
            Assert.Equal("display_code", change.FieldName);
            Assert.Equal("display_code", AuditTypeMetadata.Get<Profile>().GetProperty("Code")!.FieldName);
        }

        [Fact]
        public void AuditTable_AndExplicitOverrides_AreHonored()
        {
            Assert.Equal("Profiles", AuditTypeMetadata.Get<Profile>().TableName);
            Assert.Equal("TypeMatrix", AuditTypeMetadata.Get<TypeMatrix>().TableName);

            var entry = ChangeTracker.CreateInsert(NewProfile(), "custom_table", "pk-9")!;
            Assert.Equal("custom_table", entry.TableName);
            Assert.Equal("pk-9", entry.PrimaryKey);
        }

        [Fact]
        public void CompositeKey_IsOrderedByKeyOrder_AndEscaped()
        {
            var meta = AuditTypeMetadata.Get<CompositeRecord>();
            Assert.Equal(new[] { "Region", "Sequence" }, meta.KeyProperties.Select(p => p.Name));

            Assert.Equal("eu|7", meta.ResolvePrimaryKey(new CompositeRecord { Region = "eu", Sequence = 7 }));
            Assert.Equal("a\\|b|7", meta.ResolvePrimaryKey(new CompositeRecord { Region = "a|b", Sequence = 7 }));
            Assert.Equal("c\\\\d|1", meta.ResolvePrimaryKey(new CompositeRecord { Region = "c\\d", Sequence = 1 }));
        }

        [Fact]
        public void NoKey_ProducesEmptyPrimaryKey()
        {
            Assert.Empty(AuditTypeMetadata.Get<NoKeyRecord>().KeyProperties);
            Assert.Equal(string.Empty, ChangeTracker.CreateInsert(new NoKeyRecord { Label = "x" })!.PrimaryKey);
        }

        [Fact]
        public void FastEquality_IdenticalValuesOfEveryScalarType_AreUnchanged()
        {
            var original = NewMatrix();
            var modified = original.Clone();
            modified.Amount = 10.000m;                                                        // decimal scale only
            modified.WhenOffset = original.WhenOffset.ToOffset(TimeSpan.FromHours(7));       // same instant
            modified.Payload = new byte[] { 1, 2, 3 };                                       // new instance, same content

            Assert.Null(ChangeTracker.DetectChanges(original, modified));
        }

        [Fact]
        public void FastEquality_DetectsChangesAcrossScalarTypes()
        {
            var original = NewMatrix();
            var modified = original.Clone();
            modified.LongValue = 6;
            modified.Flag = false;
            modified.Amount = 11m;
            modified.Uid = Guid.Empty;
            modified.When = original.When.AddSeconds(1);
            modified.WhenOffset = original.WhenOffset.AddMinutes(1);
            modified.Status = RecordStatus.Active;
            modified.Payload = new byte[] { 1, 2, 3, 4 };
            modified.OptionalNumber = 5;
            modified.OptionalDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            var changes = ChangeTracker.DetectChanges(original, modified)!.Changes.ToDictionary(c => c.FieldName);

            Assert.Equal(10, changes.Count);
            Assert.Equal("false", changes["Flag"].NewValue);
            Assert.Equal("00000000-0000-0000-0000-000000000000", changes["Uid"].NewValue);
            Assert.Equal("2026-03-04T05:06:08.0000000Z", changes["When"].NewValue);
            Assert.Equal("Draft", changes["Status"].OldValue);
            Assert.Equal("Active", changes["Status"].NewValue);
            Assert.Equal("[3 bytes]", changes["Payload"].OldValue);
            Assert.Equal("[4 bytes]", changes["Payload"].NewValue);
            Assert.Null(changes["OptionalNumber"].OldValue);
            Assert.Equal("5", changes["OptionalNumber"].NewValue);
        }

        [Fact]
        public void NullableTransitions_ToAndFromNull_AreRecorded()
        {
            var original = NewMatrix();
            original.OptionalNumber = 3;
            var modified = original.Clone();
            modified.OptionalNumber = null;
            modified.Text = null;

            var changes = ChangeTracker.DetectChanges(original, modified)!.Changes.ToDictionary(c => c.FieldName);

            Assert.Equal("3", changes["OptionalNumber"].OldValue);
            Assert.Null(changes["OptionalNumber"].NewValue);
            Assert.Equal("x", changes["Text"].OldValue);
            Assert.Null(changes["Text"].NewValue);
        }

        [Fact]
        public void Snapshot_DetectsChangesSinceCapture()
        {
            var profile = NewProfile();
            var snapshot = ChangeTracker.Snapshot(profile);
            Assert.Null(ChangeTracker.DetectChangesFromSnapshot(snapshot, profile));

            profile.Score = 99m;
            var entry = ChangeTracker.DetectChangesFromSnapshot(snapshot, profile)!;

            var change = Assert.Single(entry.Changes);
            Assert.Equal("10.5", change.OldValue);
            Assert.Equal("99", change.NewValue);
            Assert.Equal(10.5m, snapshot.GetValue("score"));
        }

        [Fact]
        public void Options_ExcludeTablesAndFields_AndTruncation()
        {
            var original = NewProfile();
            var modified = original.Clone();
            modified.DisplayName = new string('z', 50);
            modified.Score = 1m;

            var excludedTable = new AuditOptions();
            excludedTable.ExcludeTables.Add("profiles");
            Assert.Null(ChangeTracker.DetectChanges(original, modified, excludedTable));

            var options = new AuditOptions { MaxValueLength = 10 };
            options.ExcludeFields.Add("Profiles.Score");
            var change = Assert.Single(ChangeTracker.DetectChanges(original, modified, options)!.Changes);
            Assert.Equal("DisplayName", change.FieldName);
            Assert.Equal(new string('z', 10), change.NewValue);
        }

        [Fact]
        public void Metadata_IsCached_AndExposesSimpleTypesOnly()
        {
            var meta = AuditTypeMetadata.Get<TypeMatrix>();
            Assert.Same(meta, AuditTypeMetadata.Get(typeof(TypeMatrix)));
            Assert.Equal("Id", Assert.Single(meta.KeyProperties).Name);
            Assert.True(AuditTypeMetadata.IsSimpleType(typeof(int?)));
            Assert.True(AuditTypeMetadata.IsSimpleType(typeof(byte[])));
            Assert.True(AuditTypeMetadata.IsSimpleType(typeof(RecordStatus)));
            Assert.False(AuditTypeMetadata.IsSimpleType(typeof(Profile)));
            Assert.False(AuditTypeMetadata.IsSimpleType(typeof(int[])));
        }
    }
}
