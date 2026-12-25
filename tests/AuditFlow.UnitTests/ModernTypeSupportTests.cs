using System;
using System.Linq;

namespace AuditFlow.UnitTests
{
    public class ModernTypeSupportTests
    {
        public class ModernTypes
        {
            public int Id { get; set; }
            public DateOnly Day { get; set; }
            public TimeOnly Time { get; set; }
            public Half Ratio { get; set; }
            public Int128 Big { get; set; }
            public UInt128 BigUnsigned { get; set; }
            public DateOnly? OptionalDay { get; set; }
        }

        [Theory]
        [InlineData(typeof(DateOnly))]
        [InlineData(typeof(TimeOnly))]
        [InlineData(typeof(Half))]
        [InlineData(typeof(Int128))]
        [InlineData(typeof(UInt128))]
        [InlineData(typeof(DateOnly?))]
        [InlineData(typeof(Int128?))]
        public void IsSimpleType_RecognizesModernScalars(Type type)
        {
            Assert.True(AuditTypeMetadata.IsSimpleType(type));
        }

        [Fact]
        public void Metadata_IncludesModernScalarProperties()
        {
            var names = AuditTypeMetadata.Get<ModernTypes>().Properties.Select(p => p.Name).ToList();
            Assert.Equal(new[] { "Id", "Day", "Time", "Ratio", "Big", "BigUnsigned", "OptionalDay" }, names);
        }

        [Fact]
        public void DetectChanges_FormatsModernScalars_CultureInvariant()
        {
            var original = new ModernTypes
            {
                Id = 1,
                Day = new DateOnly(2026, 3, 4),
                Time = new TimeOnly(13, 5, 7),
                Ratio = (Half)1.5f,
                Big = Int128.Parse("170141183460469231731687303715884105727"),
                BigUnsigned = UInt128.One
            };
            var modified = new ModernTypes
            {
                Id = 1,
                Day = new DateOnly(2026, 12, 31),
                Time = new TimeOnly(23, 59, 59),
                Ratio = (Half)2.25f,
                Big = Int128.Zero,
                BigUnsigned = UInt128.MaxValue,
                OptionalDay = new DateOnly(2027, 1, 1)
            };

            var entry = ChangeTracker.DetectChanges(original, modified)!;
            var changes = entry.Changes.ToDictionary(c => c.FieldName);

            Assert.Equal("2026-03-04", changes["Day"].OldValue);
            Assert.Equal("2026-12-31", changes["Day"].NewValue);
            Assert.Equal("13:05:07.0000000", changes["Time"].OldValue);
            Assert.Equal("1.5", changes["Ratio"].OldValue);
            Assert.Equal("2.25", changes["Ratio"].NewValue);
            Assert.Equal("170141183460469231731687303715884105727", changes["Big"].OldValue);
            Assert.Equal("0", changes["Big"].NewValue);
            Assert.Equal(UInt128.MaxValue.ToString(), changes["BigUnsigned"].NewValue);
            Assert.Null(changes["OptionalDay"].OldValue);
            Assert.Equal("2027-01-01", changes["OptionalDay"].NewValue);
        }

        [Fact]
        public void DetectChanges_UnchangedModernScalars_ProduceNoEntry()
        {
            var a = new ModernTypes { Id = 1, Day = new DateOnly(2026, 1, 1), Big = 5 };
            var b = new ModernTypes { Id = 1, Day = new DateOnly(2026, 1, 1), Big = 5 };
            Assert.Null(ChangeTracker.DetectChanges(a, b));
        }
    }
}
