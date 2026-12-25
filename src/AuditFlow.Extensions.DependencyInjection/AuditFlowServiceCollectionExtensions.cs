using System;
using System.Threading;
using System.Threading.Tasks;
using AuditFlow;
using AuditFlow.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Registration extensions for AuditFlow.
    /// </summary>
    public static class AuditFlowServiceCollectionExtensions
    {
        /// <summary>
        /// Registers AuditFlow services:
        /// <list type="bullet">
        /// <item><see cref="AuditOptions"/> (singleton).</item>
        /// <item><see cref="IAuditStore"/> (singleton): the configured store, optionally wrapped in a
        /// <see cref="ChainedAuditStore"/> and a <see cref="BufferedAuditStore"/>.</item>
        /// <item><see cref="ITransactionalAuditStore"/> (singleton) when the base store supports it and no integrity
        /// chain is configured.</item>
        /// <item><see cref="BufferedAuditStore"/> (singleton) and a hosted drain service when buffering is enabled.</item>
        /// <item><see cref="AuditContext"/> (scoped).</item>
        /// </list>
        /// </summary>
        public static IServiceCollection AddAuditFlow(this IServiceCollection services, Action<AuditFlowBuilder>? configure = null)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));

            var builder = new AuditFlowBuilder(services);
            configure?.Invoke(builder);

            var options = builder.Options;
            var storeFactory = builder.StoreFactory ?? new Func<IServiceProvider, IAuditStore>(_ => new InMemoryAuditStore());
            var signer = builder.Signer;
            var chainOptions = builder.ChainOptions;
            var bufferOptions = builder.BufferOptions;

            services.TryAddSingleton(options);
            services.TryAddSingleton(sp => new AuditStorePipeline(storeFactory(sp), signer, chainOptions, bufferOptions));
            services.TryAddSingleton<IAuditStore>(sp => sp.GetRequiredService<AuditStorePipeline>().Outer);

            bool transactional = builder.StoreFactory == null || builder.StoreIsTransactional;
            if (transactional && signer == null)
            {
                services.TryAddSingleton<ITransactionalAuditStore>(sp => (ITransactionalAuditStore)sp.GetRequiredService<AuditStorePipeline>().Base);
            }

            if (bufferOptions != null)
            {
                services.TryAddSingleton(sp => sp.GetRequiredService<AuditStorePipeline>().Buffered!);
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AuditFlowBufferDrainService>());
            }

            services.TryAddScoped(sp => new AuditContext(sp.GetRequiredService<IAuditStore>(), sp.GetRequiredService<AuditOptions>()));
            return services;
        }
    }
}

namespace AuditFlow.Extensions.DependencyInjection
{
    /// <summary>
    /// Holds the composed store pipeline so every service resolves the same instances. Disposing the container
    /// disposes the buffer (which drains pending entries); the base store is owned by its factory.
    /// </summary>
    internal sealed class AuditStorePipeline : IDisposable
    {
        public AuditStorePipeline(IAuditStore baseStore, IAuditIntegritySigner? signer, ChainedAuditStoreOptions? chainOptions, BufferedAuditStoreOptions? bufferOptions)
        {
            Base = baseStore ?? throw new InvalidOperationException("The configured audit store factory returned null.");
            IAuditStore current = Base;
            if (signer != null) current = new ChainedAuditStore(current, signer, chainOptions);
            if (bufferOptions != null)
            {
                Buffered = new BufferedAuditStore(current, bufferOptions);
                current = Buffered;
            }
            Outer = current;
        }

        public IAuditStore Base { get; }

        public BufferedAuditStore? Buffered { get; }

        public IAuditStore Outer { get; }

        public void Dispose()
        {
            Buffered?.Dispose();
        }
    }

    /// <summary>
    /// Hosted service that drains the <see cref="BufferedAuditStore"/> when the host stops, so queued entries are
    /// written before the process exits (bounded by <see cref="BufferedAuditStoreOptions.DisposeTimeout"/>).
    /// </summary>
    public sealed class AuditFlowBufferDrainService : IHostedService
    {
        private readonly BufferedAuditStore _store;

        /// <summary>Creates the service.</summary>
        public AuditFlowBufferDrainService(BufferedAuditStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc />
        public Task StopAsync(CancellationToken cancellationToken) => _store.DisposeAsync();
    }
}
