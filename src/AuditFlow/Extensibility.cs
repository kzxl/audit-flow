namespace AuditFlow
{
    /// <summary>
    /// Supplies ambient actor information (who performed the change) for new audit entries.
    /// Values are applied only to entry fields that are still <c>null</c>.
    /// </summary>
    public interface IAuditActorProvider
    {
        /// <summary>Identifier of the current actor.</summary>
        string? ActorId { get; }

        /// <summary>Display name of the current actor.</summary>
        string? ActorName { get; }

        /// <summary>Current tenant identifier.</summary>
        string? TenantId { get; }

        /// <summary>Current correlation identifier.</summary>
        string? CorrelationId { get; }
    }

    /// <summary>
    /// Mutates an audit entry before it is persisted (for example to attach metadata JSON).
    /// Enrichers run in registration order after actor information has been applied.
    /// </summary>
    public interface IAuditEnricher
    {
        /// <summary>Enriches the entry in place.</summary>
        void Enrich(AuditEntry entry);
    }

    /// <summary>
    /// Converts raw property values to their recorded textual form. When configured through
    /// <see cref="AuditOptions.FieldRedactor"/>, it is invoked for every recorded value.
    /// </summary>
    public interface IAuditFieldRedactor
    {
        /// <summary>
        /// Returns the value to record for a property.
        /// </summary>
        /// <param name="propertyName">CLR property name.</param>
        /// <param name="rawValue">Raw property value.</param>
        /// <param name="isMasked"><c>true</c> when the property carries <see cref="AuditMaskAttribute"/>.</param>
        /// <returns>The text to record, or <c>null</c>.</returns>
        string? Redact(string propertyName, object? rawValue, bool isMasked);
    }

    /// <summary>
    /// Simple immutable <see cref="IAuditActorProvider"/> holding fixed values.
    /// </summary>
    public sealed class StaticAuditActorProvider : IAuditActorProvider
    {
        /// <summary>Creates the provider.</summary>
        public StaticAuditActorProvider(string? actorId, string? actorName = null, string? tenantId = null, string? correlationId = null)
        {
            ActorId = actorId;
            ActorName = actorName;
            TenantId = tenantId;
            CorrelationId = correlationId;
        }

        /// <inheritdoc />
        public string? ActorId { get; }

        /// <inheritdoc />
        public string? ActorName { get; }

        /// <inheritdoc />
        public string? TenantId { get; }

        /// <inheritdoc />
        public string? CorrelationId { get; }
    }
}
