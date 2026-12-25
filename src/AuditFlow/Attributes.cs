using System;

namespace AuditFlow
{
    /// <summary>
    /// Excludes a property from change tracking. Ignored properties never appear in an <see cref="AuditEntry"/>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public sealed class AuditIgnoreAttribute : Attribute
    {
    }

    /// <summary>
    /// Marks a property as sensitive. Changes are still detected on raw values, but both the
    /// before and after values are replaced with a mask (or routed through
    /// <see cref="AuditOptions.FieldRedactor"/>) before they are recorded.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public sealed class AuditMaskAttribute : Attribute
    {
        /// <summary>
        /// Masks the property using <see cref="AuditOptions.DefaultMaskValue"/> (default <c>"***"</c>).
        /// </summary>
        public AuditMaskAttribute()
        {
        }

        /// <summary>
        /// Masks the property using an explicit mask value.
        /// </summary>
        /// <param name="maskValue">Replacement text recorded instead of the raw value.</param>
        public AuditMaskAttribute(string maskValue)
        {
            MaskValue = maskValue;
        }

        /// <summary>
        /// Explicit mask value, or <c>null</c> to fall back to <see cref="AuditOptions.DefaultMaskValue"/>.
        /// </summary>
        public string? MaskValue { get; }
    }

    /// <summary>
    /// Overrides the logical table name recorded for an entity type.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
    public sealed class AuditTableAttribute : Attribute
    {
        /// <summary>Creates the attribute.</summary>
        /// <param name="name">Logical table name.</param>
        public AuditTableAttribute(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Table name must not be empty.", nameof(name));
            Name = name;
        }

        /// <summary>Logical table name.</summary>
        public string Name { get; }
    }

    /// <summary>
    /// Overrides the field name recorded for a property.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public sealed class AuditColumnAttribute : Attribute
    {
        /// <summary>Creates the attribute.</summary>
        /// <param name="name">Recorded field name.</param>
        public AuditColumnAttribute(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Column name must not be empty.", nameof(name));
            Name = name;
        }

        /// <summary>Recorded field name.</summary>
        public string Name { get; }
    }

    /// <summary>
    /// Marks a property as part of the entity key. Multiple key properties form a composite key,
    /// ordered by <see cref="Order"/> and then by property name (ordinal), and joined with
    /// <see cref="AuditTypeMetadata.CompositeKeySeparator"/>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public sealed class AuditKeyAttribute : Attribute
    {
        /// <summary>Creates the attribute with order 0.</summary>
        public AuditKeyAttribute()
        {
        }

        /// <summary>Creates the attribute with an explicit composite key order.</summary>
        /// <param name="order">Position of the property within a composite key.</param>
        public AuditKeyAttribute(int order)
        {
            Order = order;
        }

        /// <summary>Position of the property within a composite key.</summary>
        public int Order { get; }
    }
}
