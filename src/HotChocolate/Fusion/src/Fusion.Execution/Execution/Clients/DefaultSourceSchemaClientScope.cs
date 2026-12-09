using System.Collections.Concurrent;
using HotChocolate.Features;
using HotChocolate.Fusion.Types;
using HotChocolate.Language;

namespace HotChocolate.Fusion.Execution.Clients;

public sealed class DefaultSourceSchemaClientScope : ISourceSchemaClientScope
{
#if NET9_0_OR_GREATER
    private readonly Lock _sync = new();
#else
    private readonly object _sync = new();
#endif
    private readonly ConcurrentDictionary<(string Name, OperationType Type), ClientEntry> _clients = [];
    private readonly ISourceSchemaClientFactory[] _clientFactories;
    private readonly FusionSchemaDefinition _schemaDefinition;
    private readonly SourceSchemaClientConfigurations _configurations;
    private ClientSlot[] _fastClients = [];
    private long _requestTimestamp;
    private int _ownedClientCount;
    private bool _disposed;

    public DefaultSourceSchemaClientScope(
        FusionSchemaDefinition schemaDefinition,
        ISourceSchemaClientFactory[] clientFactories)
    {
        ArgumentNullException.ThrowIfNull(schemaDefinition);
        ArgumentNullException.ThrowIfNull(clientFactories);

        _clientFactories = clientFactories;
        _schemaDefinition = schemaDefinition;
        _configurations = schemaDefinition.Features.GetRequired<SourceSchemaClientConfigurations>();
    }

    public ISourceSchemaClient GetClient(string name, OperationType operationType)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        var fastClients = Volatile.Read(ref _fastClients);
        var requestTimestamp = _requestTimestamp;

        for (var i = 0; i < fastClients.Length; i++)
        {
            ref readonly var slot = ref fastClients[i];

            if (ReferenceEquals(slot.Name, name)
                && slot.OperationType == operationType
                && slot.Entry.IsValid(requestTimestamp))
            {
                return slot.Entry.Client;
            }
        }

        var key = (name, operationType);

        if (_clients.TryGetValue(key, out var entry) && entry.IsValid(requestTimestamp))
        {
            return entry.Client;
        }

        lock (_sync)
        {
            if (!_clients.TryGetValue(key, out entry) || !entry.IsValid(_requestTimestamp))
            {
                if (!_configurations.TryGet(name, operationType, out var config))
                {
                    throw ThrowHelper.ClientConfigurationNotFound(name, operationType);
                }

                // A shared client that is no longer valid is replaced, not disposed.
                entry = CreateClient(config);
                _clients[key] = entry;
                UpdateFastClientsLocked(name, operationType, entry);

                if (entry.SharedClient is null)
                {
                    _ownedClientCount++;
                }
            }
        }

        return entry.Client;
    }

    private void UpdateFastClientsLocked(string name, OperationType operationType, ClientEntry entry)
    {
        const int maxFastClients = 16;
        var current = _fastClients;

        for (var i = 0; i < current.Length; i++)
        {
            if (current[i].OperationType == operationType
                && string.Equals(current[i].Name, name, StringComparison.Ordinal))
            {
                var updated = new ClientSlot[current.Length];
                Array.Copy(current, updated, current.Length);
                updated[i] = new ClientSlot(name, operationType, entry);
                Volatile.Write(ref _fastClients, updated);
                return;
            }
        }

        if (current.Length >= maxFastClients)
        {
            return;
        }

        var grown = new ClientSlot[current.Length + 1];
        Array.Copy(current, grown, current.Length);
        grown[current.Length] = new ClientSlot(name, operationType, entry);
        Volatile.Write(ref _fastClients, grown);
    }

    /// <summary>
    /// Starts a request that takes shared clients which are valid at the given
    /// <see cref="System.Diagnostics.Stopwatch"/> timestamp.
    /// </summary>
    internal void BeginRequest(long timestamp) => _requestTimestamp = timestamp;

    private ClientEntry CreateClient(ISourceSchemaClientConfiguration configuration)
    {
        var factory = GetFactory(configuration);

        if (factory is ISharedSourceSchemaClientFactory sharedFactory
            && sharedFactory.TryGetSharedClient(_schemaDefinition, configuration, out var sharedClient))
        {
            return new ClientEntry(sharedClient.Client, sharedClient);
        }

        return new ClientEntry(factory.CreateClient(_schemaDefinition, configuration), SharedClient: null);
    }

    private ISourceSchemaClientFactory GetFactory(ISourceSchemaClientConfiguration configuration)
    {
        var factories = _clientFactories;

        if (factories.Length > 0 && factories[0].CanHandle(configuration))
        {
            return factories[0];
        }

        if (factories.Length > 1 && factories[1].CanHandle(configuration))
        {
            return factories[1];
        }

        if (factories.Length > 2 && factories[2].CanHandle(configuration))
        {
            return factories[2];
        }

        if (factories.Length > 3 && factories[3].CanHandle(configuration))
        {
            return factories[3];
        }

        if (factories.Length > 4)
        {
            for (var i = 4; i < factories.Length; i++)
            {
                if (factories[i].CanHandle(configuration))
                {
                    return factories[i];
                }
            }
        }

        throw new NotSupportedException(
            $"No client factory found for configuration type: {configuration.GetType().Name}.");
    }

    /// <summary>
    /// Ends the current request so the scope can serve the next one. Shared clients are kept;
    /// all other clients are disposed.
    /// </summary>
    internal ValueTask ResetAsync()
    {
        if (_disposed || _ownedClientCount == 0)
        {
            return ValueTask.CompletedTask;
        }

        return DisposeOwnedClientsAsync();
    }

    private async ValueTask DisposeOwnedClientsAsync()
    {
        var removedAny = false;

        foreach (var (key, entry) in _clients)
        {
            // Shared clients may still be in use by other requests, so they are never disposed.
            if (entry.SharedClient is null)
            {
                _clients.TryRemove(key, out _);
                removedAny = true;
                await entry.Client.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (removedAny)
        {
            RebuildFastClients();
        }

        _ownedClientCount = 0;
    }

    private void RebuildFastClients()
    {
        lock (_sync)
        {
            if (_clients.IsEmpty)
            {
                Volatile.Write(ref _fastClients, []);
                return;
            }

            var count = Math.Min(_clients.Count, 16);
            var rebuilt = new ClientSlot[count];
            var i = 0;

            foreach (var (key, entry) in _clients)
            {
                if (i == count)
                {
                    break;
                }

                rebuilt[i++] = new ClientSlot(key.Name, key.Type, entry);
            }

            Volatile.Write(ref _fastClients, i == count ? rebuilt : rebuilt[..i]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await DisposeOwnedClientsAsync().ConfigureAwait(false);
        _clients.Clear();
        Volatile.Write(ref _fastClients, []);
    }

    private readonly record struct ClientSlot(string Name, OperationType OperationType, ClientEntry Entry);

    private readonly record struct ClientEntry(ISourceSchemaClient Client, SharedSourceSchemaClient? SharedClient)
    {
        public bool IsValid(long requestTimestamp)
            => SharedClient is null || SharedClient.IsValid(requestTimestamp);
    }
}
