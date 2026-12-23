using System;
using System.Collections.Generic;
using System.IO;
using GameCult.Caching;
using GameCult.Caching.MessagePack;

namespace BadDay.Core;

public sealed record SandboxSceneEntry(string Key, string Name);

/// <summary>
/// Single-file CultCache (.cc) persistence for <see cref="SandboxSceneDef"/> records.
/// </summary>
public sealed class SandboxSceneStore : IDisposable
{
    private static readonly CultDocumentRegistry Registry = CultDocumentRegistry.ForTypes(new[] { typeof(SandboxSceneDef) });
    private readonly CultCache _cache;
    private bool _disposed;

    public SandboxSceneStore(string storePath)
    {
        if (string.IsNullOrWhiteSpace(storePath))
            throw new ArgumentException("Store path must be non-empty.", nameof(storePath));

        string fullPath = Path.GetFullPath(storePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _cache = CultCacheMessagePack.Create(fullPath, new CultCacheOpenOptions
        {
            Registry = Registry,
        });
    }

    public void Save(string key, SandboxSceneDef scene)
    {
        Live();
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Record key must be non-empty.", nameof(key));
        if (scene is null)
            throw new ArgumentNullException(nameof(scene));

        scene.Validate();
        var copy = scene.Clone();
        var recordKey = new CultRecordKey(key);
        if (!_cache.Commit(b => b.Upsert(typeof(SandboxSceneDef), copy, recordKey)))
            throw new InvalidOperationException($"Failed to commit sandbox scene '{key}'.");
    }

    public SandboxSceneDef? Load(string key)
    {
        Live();
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Record key must be non-empty.", nameof(key));

        return _cache.Get<SandboxSceneDef>(new CultRecordKey(key))?.Clone();
    }

    public bool Delete(string key)
    {
        Live();
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Record key must be non-empty.", nameof(key));

        var recordKey = new CultRecordKey(key);
        if (_cache.GetStored(recordKey) is null) return false;
        return _cache.Commit(b => b.Remove(recordKey));
    }

    public IReadOnlyList<SandboxSceneEntry> List()
    {
        Live();
        var entries = new List<SandboxSceneEntry>();
        foreach (var stored in _cache.AllStoredDocuments)
        {
            if (stored.Document is SandboxSceneDef scene)
                entries.Add(new SandboxSceneEntry(stored.Key.Value, scene.Name));
        }
        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));
        return entries;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cache.Dispose();
    }

    private void Live() => ObjectDisposedException.ThrowIf(_disposed, this);
}
