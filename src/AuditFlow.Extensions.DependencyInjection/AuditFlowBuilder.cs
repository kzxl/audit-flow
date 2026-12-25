using System;
using Microsoft.Extensions.DependencyInjection;

namespace AuditFlow.Extensions.DependencyInjection
{
    /// <summary>
    /// Fluent configuration used by <c>services.AddAuditFlow(...)</c>. The resulting store pipeline is
    /// <c>base store → ChainedAuditStore (optional) → BufferedAuditStore (optional)</c>, registered as a singleton
    /// <see cref="IAuditStore"/>.
    /// </summary>
    public sealed class AuditFlowBuilder
    {
        internal AuditFlowBuilder(IServiceCollection services)
        {
            Services = services;
        }

        /// <summary>Service collection being configured.</summary>
        public IServiceCollection Services { get; }

        /// <summary>Options registered as a singleton and shared by every registered component.</summary>
        public AuditOptions Options { get; } = new AuditOptions();

        internal Func<IServiceProvider, IAuditStore>? StoreFactory { get; private set; }

        internal bool StoreIsTransactional { get; private set; }

        internal IAuditIntegritySigner? Signer { get; private set; }

        internal ChainedAuditStoreOptions? ChainOptions { get; private set; }

        internal BufferedAuditStoreOptions? BufferOptions { get; private set; }

        /// <summary>Configures <see cref="Options"/>.</summary>
        public AuditFlowBuilder Configure(Action<AuditOptions> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));
            configure(Options);
            return this;
        }

        /// <summary>
        /// Uses a store created by a factory (invoked once; the store is a singleton). When
        /// <typeparamref name="TStore"/> implements <see cref="ITransactionalAuditStore"/> and no integrity chain is
        /// configured, the store is also registered as <see cref="ITransactionalAuditStore"/>.
        /// </summary>
        public AuditFlowBuilder UseStore<TStore>(Func<IServiceProvider, TStore> factory) where TStore : class, IAuditStore
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            StoreFactory = sp => factory(sp);
            StoreIsTransactional = typeof(ITransactionalAuditStore).IsAssignableFrom(typeof(TStore));
            return this;
        }

        /// <summary>Uses a store type constructed from the container (constructor injection).</summary>
        public AuditFlowBuilder UseStore<TStore>() where TStore : class, IAuditStore
        {
            return UseStore(sp => ActivatorUtilities.CreateInstance<TStore>(sp));
        }

        /// <summary>Uses an <see cref="InMemoryAuditStore"/> (the default when no store is configured).</summary>
        public AuditFlowBuilder UseInMemoryStore()
        {
            return UseStore(_ => new InMemoryAuditStore());
        }

        /// <summary>
        /// Seals every entry into a per-stream tamper-evidence chain with <see cref="ChainedAuditStore"/>
        /// (single-node; see its remarks). When enabled, the base store is not exposed as
        /// <see cref="ITransactionalAuditStore"/> so that no write can bypass the chain.
        /// </summary>
        public AuditFlowBuilder UseIntegrityChain(IAuditIntegritySigner signer, Action<ChainedAuditStoreOptions>? configure = null)
        {
            Signer = signer ?? throw new ArgumentNullException(nameof(signer));
            ChainOptions = new ChainedAuditStoreOptions();
            configure?.Invoke(ChainOptions);
            return this;
        }

        /// <summary>
        /// Wraps the pipeline in a <see cref="BufferedAuditStore"/> and registers a hosted service that drains the
        /// buffer when the host stops.
        /// </summary>
        public AuditFlowBuilder UseBuffering(Action<BufferedAuditStoreOptions>? configure = null)
        {
            BufferOptions = new BufferedAuditStoreOptions();
            configure?.Invoke(BufferOptions);
            return this;
        }

        /// <summary>Adds an enricher to <see cref="AuditOptions.Enrichers"/>.</summary>
        public AuditFlowBuilder AddEnricher(IAuditEnricher enricher)
        {
            if (enricher == null) throw new ArgumentNullException(nameof(enricher));
            Options.Enrichers.Add(enricher);
            return this;
        }

        /// <summary>Sets <see cref="AuditOptions.ActorProvider"/> (a singleton that reads ambient state).</summary>
        public AuditFlowBuilder UseActorProvider(IAuditActorProvider provider)
        {
            Options.ActorProvider = provider ?? throw new ArgumentNullException(nameof(provider));
            return this;
        }
    }
}
