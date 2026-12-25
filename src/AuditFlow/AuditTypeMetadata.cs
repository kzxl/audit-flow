using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;

namespace AuditFlow
{
    /// <summary>
    /// Compiled, cached accessor for one auditable property. Getters and equality comparers are compiled
    /// expression delegates, so change detection performs no reflection after the first use of a type.
    /// </summary>
    public sealed class AuditPropertyAccessor
    {
        private static readonly MethodInfo BytesEqualMethod =
            typeof(AuditValueComparer).GetMethod(nameof(AuditValueComparer.BytesEqual), BindingFlags.Public | BindingFlags.Static)!;

        private readonly Func<object, object, bool> _entityValuesEqual;

        internal AuditPropertyAccessor(PropertyInfo property, Type entityType)
        {
            Property = property ?? throw new ArgumentNullException(nameof(property));
            Name = property.Name;
            PropertyType = property.PropertyType;

            var column = property.GetCustomAttribute<AuditColumnAttribute>(true);
            FieldName = column?.Name ?? property.Name;

            var mask = property.GetCustomAttribute<AuditMaskAttribute>(true);
            IsMasked = mask != null;
            MaskValue = mask?.MaskValue;

            var key = property.GetCustomAttribute<AuditKeyAttribute>(true);
            IsExplicitKey = key != null;
            KeyOrder = key?.Order ?? 0;

            Getter = CompileGetter(property, entityType);
            _entityValuesEqual = CompileEqualityComparer(property, entityType);
        }

        /// <summary>Underlying property.</summary>
        public PropertyInfo Property { get; }

        /// <summary>CLR property name.</summary>
        public string Name { get; }

        /// <summary>Recorded field name (<see cref="AuditColumnAttribute"/> or the property name).</summary>
        public string FieldName { get; }

        /// <summary>Declared property type.</summary>
        public Type PropertyType { get; }

        /// <summary><c>true</c> when the property carries <see cref="AuditMaskAttribute"/>.</summary>
        public bool IsMasked { get; }

        /// <summary>Explicit mask value, or <c>null</c> to use <see cref="AuditOptions.DefaultMaskValue"/>.</summary>
        public string? MaskValue { get; }

        /// <summary><c>true</c> when the property carries <see cref="AuditKeyAttribute"/>.</summary>
        public bool IsExplicitKey { get; }

        /// <summary>Composite key order from <see cref="AuditKeyAttribute"/>.</summary>
        public int KeyOrder { get; }

        /// <summary>Compiled boxed getter.</summary>
        public Func<object, object?> Getter { get; }

        /// <summary>
        /// Compares this property on two entity instances using a typed comparer (no boxing for value types).
        /// </summary>
        public bool ValuesEqual(object left, object right)
        {
            return _entityValuesEqual(left, right);
        }

        private static Func<object, object?> CompileGetter(PropertyInfo property, Type entityType)
        {
            var instance = Expression.Parameter(typeof(object), "instance");
            var access = Expression.Property(Expression.Convert(instance, entityType), property);
            var body = Expression.Convert(access, typeof(object));
            return Expression.Lambda<Func<object, object?>>(body, instance).Compile();
        }

        private static Func<object, object, bool> CompileEqualityComparer(PropertyInfo property, Type entityType)
        {
            var left = Expression.Parameter(typeof(object), "left");
            var right = Expression.Parameter(typeof(object), "right");
            var leftValue = Expression.Property(Expression.Convert(left, entityType), property);
            var rightValue = Expression.Property(Expression.Convert(right, entityType), property);

            Expression body;
            if (property.PropertyType == typeof(byte[]))
            {
                body = Expression.Call(BytesEqualMethod, leftValue, rightValue);
            }
            else
            {
                var comparerType = typeof(EqualityComparer<>).MakeGenericType(property.PropertyType);
                var defaultComparer = Expression.Property(null, comparerType.GetProperty(nameof(EqualityComparer<object>.Default))!);
                var equals = comparerType.GetMethod(nameof(EqualityComparer<object>.Equals), new[] { property.PropertyType, property.PropertyType })!;
                body = Expression.Call(defaultComparer, equals, leftValue, rightValue);
            }

            return Expression.Lambda<Func<object, object, bool>>(body, left, right).Compile();
        }
    }

    /// <summary>
    /// Thread-safe cached metadata for an audited entity type: table name, auditable properties and key accessors.
    /// </summary>
    public sealed class AuditTypeMetadata
    {
        /// <summary>Separator used to join composite key values.</summary>
        public const string CompositeKeySeparator = "|";

        private static readonly ConcurrentDictionary<Type, AuditTypeMetadata> Cache =
            new ConcurrentDictionary<Type, AuditTypeMetadata>();

        private readonly Dictionary<string, AuditPropertyAccessor> _lookup;

        private AuditTypeMetadata(Type entityType)
        {
            EntityType = entityType;
            EntityTypeName = entityType.FullName ?? entityType.Name;
            TableName = ResolveTableName(entityType);

            var all = entityType
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead
                         && p.GetMethod != null
                         && p.GetMethod.IsPublic
                         && p.GetIndexParameters().Length == 0)
                .GroupBy(p => p.Name, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(p => Depth(p.DeclaringType)).First()) // prefer most-derived (handles 'new' shadowing)
                .Where(p => IsSimpleType(p.PropertyType)
                         && p.GetCustomAttribute<AuditIgnoreAttribute>(true) == null)
                .OrderBy(p => p.MetadataToken)
                .Select(p => new AuditPropertyAccessor(p, entityType))
                .ToList();

            Properties = all.AsReadOnly();
            _lookup = new Dictionary<string, AuditPropertyAccessor>(StringComparer.OrdinalIgnoreCase);
            foreach (var accessor in all)
            {
                if (!_lookup.ContainsKey(accessor.Name)) _lookup.Add(accessor.Name, accessor);
            }

            KeyProperties = ResolveKeyProperties(entityType, all).AsReadOnly();
        }

        /// <summary>Entity CLR type.</summary>
        public Type EntityType { get; }

        /// <summary>Full CLR type name recorded in <see cref="AuditEntry.EntityType"/>.</summary>
        public string EntityTypeName { get; }

        /// <summary>Logical table name (<see cref="AuditTableAttribute"/>, a <c>TableAttribute</c>, or the type name).</summary>
        public string TableName { get; }

        /// <summary>Auditable properties in declaration order.</summary>
        public IReadOnlyList<AuditPropertyAccessor> Properties { get; }

        /// <summary>Key properties in deterministic composite order. Empty when no key could be resolved.</summary>
        public IReadOnlyList<AuditPropertyAccessor> KeyProperties { get; }

        /// <summary>Returns the cached metadata for a type.</summary>
        public static AuditTypeMetadata Get(Type entityType)
        {
            if (entityType == null) throw new ArgumentNullException(nameof(entityType));
            return Cache.GetOrAdd(entityType, t => new AuditTypeMetadata(t));
        }

        /// <summary>Returns the cached metadata for a type.</summary>
        public static AuditTypeMetadata Get<T>() => Get(typeof(T));

        /// <summary>Finds an auditable property by name (case-insensitive).</summary>
        public AuditPropertyAccessor? GetProperty(string name)
        {
            if (name == null) return null;
            return _lookup.TryGetValue(name, out var accessor) ? accessor : null;
        }

        /// <summary>
        /// Resolves the primary key of an entity. Composite keys are joined with <see cref="CompositeKeySeparator"/>;
        /// separator and backslash characters inside key values are escaped with a backslash.
        /// </summary>
        /// <returns>The key, or <c>null</c> when the type has no key properties.</returns>
        public string? ResolvePrimaryKey(object? entity)
        {
            if (entity == null || KeyProperties.Count == 0) return null;
            if (KeyProperties.Count == 1)
                return AuditValueFormatter.FormatKey(KeyProperties[0].Getter(entity));

            var sb = new StringBuilder();
            for (int i = 0; i < KeyProperties.Count; i++)
            {
                if (i > 0) sb.Append(CompositeKeySeparator);
                var part = AuditValueFormatter.FormatKey(KeyProperties[i].Getter(entity)) ?? string.Empty;
                sb.Append(part.Replace("\\", "\\\\").Replace(CompositeKeySeparator, "\\" + CompositeKeySeparator));
            }
            return sb.ToString();
        }

        /// <summary>Returns <c>true</c> for types tracked as scalar values.</summary>
        public static bool IsSimpleType(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            return type.IsPrimitive
                || type.IsEnum
                || type == typeof(string)
                || type == typeof(decimal)
                || type == typeof(DateTime)
                || type == typeof(DateTimeOffset)
                || type == typeof(TimeSpan)
                || type == typeof(Guid)
#if NET6_0_OR_GREATER
                || type == typeof(DateOnly)
                || type == typeof(TimeOnly)
                || type == typeof(Half)
#endif
#if NET7_0_OR_GREATER
                || type == typeof(Int128)
                || type == typeof(UInt128)
#endif
                || type == typeof(byte[]);
        }

        private static int Depth(Type? type)
        {
            int depth = 0;
            while (type != null)
            {
                depth++;
                type = type.BaseType;
            }
            return depth;
        }

        private static List<AuditPropertyAccessor> ResolveKeyProperties(Type entityType, List<AuditPropertyAccessor> properties)
        {
            // 1. Explicit [AuditKey]
            var keys = properties.Where(p => p.IsExplicitKey).ToList();

            // 2. Data annotation style [Key] or [Column(IsPrimaryKey = true)], matched by attribute name (no dependency).
            if (keys.Count == 0)
                keys = properties.Where(p => HasKeyAnnotation(p.Property)).ToList();

            // 3. Naming convention: "Id" or "{TypeName}Id".
            if (keys.Count == 0)
            {
                var byConvention = properties.FirstOrDefault(p => string.Equals(p.Name, "Id", StringComparison.OrdinalIgnoreCase))
                    ?? properties.FirstOrDefault(p => string.Equals(p.Name, entityType.Name + "Id", StringComparison.OrdinalIgnoreCase));
                if (byConvention != null) keys.Add(byConvention);
            }

            return keys
                .OrderBy(p => p.KeyOrder)
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .ToList();
        }

        private static bool HasKeyAnnotation(PropertyInfo property)
        {
            foreach (var attr in property.GetCustomAttributes(true))
            {
                var attrType = attr.GetType();
                if (attrType.Name == "KeyAttribute")
                    return true;

                if (attrType.Name == "ColumnAttribute")
                {
                    var isPk = attrType.GetProperty("IsPrimaryKey");
                    if (isPk != null && isPk.PropertyType == typeof(bool) && isPk.GetValue(attr, null) is bool b && b)
                        return true;
                }
            }
            return false;
        }

        private static string ResolveTableName(Type type)
        {
            var auditTable = type.GetCustomAttribute<AuditTableAttribute>(true);
            if (auditTable != null) return auditTable.Name;

            foreach (var attr in type.GetCustomAttributes(true))
            {
                var attrType = attr.GetType();
                if (attrType.Name == "TableAttribute")
                {
                    var nameProp = attrType.GetProperty("Name");
                    if (nameProp?.GetValue(attr, null) is string name && !string.IsNullOrEmpty(name))
                        return name;
                }
            }
            return type.Name;
        }
    }

    /// <summary>
    /// Typed value comparison helpers used by compiled comparers and snapshot comparison.
    /// </summary>
    public static class AuditValueComparer
    {
        /// <summary>Ordinal byte-array equality; two <c>null</c> arrays are equal.</summary>
        public static bool BytesEqual(byte[]? left, byte[]? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i]) return false;
            }
            return true;
        }

        /// <summary>
        /// Equality of two boxed scalar values: byte arrays by content, strings ordinal, decimals by value
        /// (so <c>10.0m</c> equals <c>10.000m</c>), everything else via <see cref="object.Equals(object)"/>.
        /// </summary>
        public static bool BoxedEquals(object? left, object? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null) return false;
            if (left is byte[] lb && right is byte[] rb) return BytesEqual(lb, rb);
            if (left is string ls && right is string rs) return string.Equals(ls, rs, StringComparison.Ordinal);
            return left.Equals(right);
        }
    }

    /// <summary>
    /// Culture-invariant formatting of scalar values for audit records.
    /// </summary>
    public static class AuditValueFormatter
    {
        /// <summary>Formats a scalar value. Returns <c>null</c> for <c>null</c>.</summary>
        public static string? Format(object? value)
        {
            switch (value)
            {
                case null: return null;
                case string s: return s;
                case DateTime dt: return dt.ToString("O", CultureInfo.InvariantCulture);
                case DateTimeOffset dto: return dto.ToString("O", CultureInfo.InvariantCulture);
                case TimeSpan ts: return ts.ToString("c", CultureInfo.InvariantCulture);
                case Guid g: return g.ToString("D");
                case bool b: return b ? "true" : "false";
                case byte[] bytes: return "[" + bytes.Length.ToString(CultureInfo.InvariantCulture) + " bytes]";
                case float f: return f.ToString("R", CultureInfo.InvariantCulture);
                case double d: return d.ToString("R", CultureInfo.InvariantCulture);
#if NET6_0_OR_GREATER
                case DateOnly date: return date.ToString("O", CultureInfo.InvariantCulture);
                case TimeOnly time: return time.ToString("O", CultureInfo.InvariantCulture);
                case Half half: return half.ToString(CultureInfo.InvariantCulture);
#endif
                case Enum e: return e.ToString();
                case IFormattable formattable: return formattable.ToString(null, CultureInfo.InvariantCulture);
                default: return value.ToString();
            }
        }

        /// <summary>Formats a key value. Byte arrays are rendered as Base64 so that they remain unique.</summary>
        public static string? FormatKey(object? value)
        {
            return value is byte[] bytes ? Convert.ToBase64String(bytes) : Format(value);
        }

        /// <summary>Truncates text to at most <paramref name="maxLength"/> characters without splitting a surrogate pair.</summary>
        public static string? Truncate(string? value, int maxLength)
        {
            if (value == null || value.Length <= maxLength) return value;
            if (maxLength < 1) return string.Empty;
            int length = maxLength;
            if (char.IsHighSurrogate(value[length - 1])) length--;
            return value.Substring(0, length);
        }
    }
}
