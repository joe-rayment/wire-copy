// Licensed under the MIT License. See LICENSE in the repository root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;
using WireCopy.Infrastructure.Documents;

namespace WireCopy.Infrastructure.Browser.Cache;

/// <summary>
/// Disk-backed persistence for page cache entries.
/// Each entry is stored as an individual JSON file named by SHA256 hash of the normalized URL.
/// Uses atomic writes (tmp-then-rename) to prevent corruption.
/// </summary>
internal sealed class DiskCacheStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _cacheDirectory;
    private readonly long _maxDiskSizeBytes;
    private readonly ILogger _logger;

    public DiskCacheStore(string cacheDirectory, ILogger logger, long maxDiskSizeBytes = 500L * 1024 * 1024)
    {
        _cacheDirectory = cacheDirectory;
        _maxDiskSizeBytes = maxDiskSizeBytes;
        _logger = logger;
    }

    /// <summary>
    /// Gets the configured maximum disk cache size in bytes.
    /// </summary>
    public long MaxDiskSizeBytes => _maxDiskSizeBytes;

    /// <summary>
    /// Loads all non-expired cache entries from disk.
    /// Corrupt or expired files are deleted during load.
    /// </summary>
    public List<(PageLoadResult Result, CacheEntryMetadata Metadata)> LoadAll()
    {
        var results = new List<(PageLoadResult, CacheEntryMetadata)>();

        if (!Directory.Exists(_cacheDirectory))
        {
            return results;
        }

        // Clean up orphaned .tmp files from interrupted writes
        foreach (var tmpFile in Directory.EnumerateFiles(_cacheDirectory, "*.tmp"))
        {
            try
            {
                File.Delete(tmpFile);
            }
            catch
            {
                // Best effort cleanup
            }
        }

        foreach (var filePath in Directory.EnumerateFiles(_cacheDirectory, "*.json")
                     .Where(f => !f.EndsWith(".build.json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var json = File.ReadAllText(filePath);
                var persisted = JsonSerializer.Deserialize<PersistedCacheEntry>(json, JsonOptions);
                if (persisted == null)
                {
                    File.Delete(filePath);
                    continue;
                }

                if (DateTime.UtcNow >= persisted.ExpiresAtUtc)
                {
                    File.Delete(filePath);
                    continue;
                }

                var metadata = new CacheEntryMetadata
                {
                    RequestUrl = persisted.RequestUrl,
                    FinalUrl = persisted.FinalUrl,
                    NormalizedUrl = persisted.NormalizedUrl,
                    CachedAtUtc = persisted.CachedAtUtc,
                    ExpiresAtUtc = persisted.ExpiresAtUtc,
                    LastAccessedAtUtc = persisted.LastAccessedAtUtc,
                    SizeBytes = persisted.SizeBytes,
                };

                var pageMetadata = new PageMetadata
                {
                    Title = persisted.Title ?? string.Empty,
                    Description = persisted.Description,
                    CanonicalUrl = persisted.CanonicalUrl,
                    Author = persisted.Author,
                    PublishedDate = persisted.PublishedDate,
                    FaviconUrl = persisted.FaviconUrl,
                };

                var result = new PageLoadResult
                {
                    Success = true,
                    Url = persisted.FinalUrl,
                    Html = persisted.Html,
                    Metadata = pageMetadata,
                    StatusCode = persisted.StatusCode,
                    FetchMethod = (FetchMethod)persisted.FetchMethod,
                };

                results.Add((result, metadata));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load cache entry from {Path}, deleting", filePath);
                try
                {
                    File.Delete(filePath);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
        }

        _logger.LogInformation("Loaded {Count} cache entries from disk", results.Count);

        EnforceSizeLimit();

        return results;
    }

    /// <summary>
    /// Writes a cache entry to disk atomically.
    /// </summary>
    public void Write(string normalizedUrl, PageLoadResult result, CacheEntryMetadata metadata)
    {
        if (InAppAddress.Is(normalizedUrl))
        {
            return; // workspace-80vp3: a private document never reaches the disk
        }

        try
        {
            EnsureDirectoryExists();

            var persisted = new PersistedCacheEntry
            {
                RequestUrl = metadata.RequestUrl,
                FinalUrl = metadata.FinalUrl,
                NormalizedUrl = normalizedUrl,
                Html = result.Html,
                StatusCode = result.StatusCode,
                FetchMethod = (int)result.FetchMethod,
                Title = result.Metadata?.Title,
                Description = result.Metadata?.Description,
                CanonicalUrl = result.Metadata?.CanonicalUrl,
                Author = result.Metadata?.Author,
                PublishedDate = result.Metadata?.PublishedDate,
                FaviconUrl = result.Metadata?.FaviconUrl,
                CachedAtUtc = metadata.CachedAtUtc,
                ExpiresAtUtc = metadata.ExpiresAtUtc,
                LastAccessedAtUtc = metadata.LastAccessedAtUtc,
                SizeBytes = metadata.SizeBytes,
            };

            var json = JsonSerializer.Serialize(persisted, JsonOptions);
            var filePath = GetFilePath(normalizedUrl);
            var tmpPath = filePath + ".tmp";

            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, filePath, overwrite: true);

            EnforceSizeLimit();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist cache entry for {Url}", normalizedUrl);
        }
    }

    /// <summary>
    /// Deletes a single cache entry from disk.
    /// </summary>
    public void Delete(string normalizedUrl)
    {
        try
        {
            var filePath = GetFilePath(normalizedUrl);
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete cache entry for {Url}", normalizedUrl);
        }
    }

    /// <summary>
    /// Deletes a build cache entry from disk.
    /// </summary>
    public void DeleteBuildCache(string normalizedUrl)
    {
        try
        {
            var filePath = GetBuildCacheFilePath(normalizedUrl);
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete build cache entry for {Url}", normalizedUrl);
        }
    }

    /// <summary>
    /// Deletes all cache entries from disk.
    /// </summary>
    public void ClearAll()
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(_cacheDirectory, "*.json"))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // Best effort cleanup
                }
            }

            foreach (var file in Directory.EnumerateFiles(_cacheDirectory, "*.tmp"))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clear disk cache");
        }
    }

    /// <summary>
    /// Gets the number of .json cache files on disk.
    /// </summary>
    public int GetFileCount()
    {
        if (!Directory.Exists(_cacheDirectory))
        {
            return 0;
        }

        return Directory.GetFiles(_cacheDirectory, "*.json")
            .Count(f => !f.EndsWith(".build.json", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Gets the total size of all .json cache files on disk in bytes.
    /// </summary>
    public long GetTotalSizeBytes()
    {
        if (!Directory.Exists(_cacheDirectory))
        {
            return 0;
        }

        return new DirectoryInfo(_cacheDirectory)
            .EnumerateFiles("*.json")
            .Where(f => !f.Name.EndsWith(".build.json", StringComparison.OrdinalIgnoreCase))
            .Sum(f => f.Length);
    }

    /// <summary>
    /// Writes a PageBuildCache to disk as a separate .build.json file.
    /// </summary>
    public void WriteBuildCache(string normalizedUrl, PageBuildCache buildCache)
    {
        if (InAppAddress.Is(normalizedUrl))
        {
            return; // workspace-80vp3: a private document never reaches the disk
        }

        try
        {
            EnsureDirectoryExists();

            var persisted = new PersistedBuildCache
            {
                // The key this file was written under (the request URL, which can differ from FinalUrl after a
                // redirect); loading re-keys by it so the request-URL lookup survives a restart (workspace-o9g9i).
                NormalizedUrl = normalizedUrl,
                FinalUrl = buildCache.FinalUrl,
                Classification = (int)buildCache.Classification,
                ClassificationVersion = buildCache.ClassificationVersion,
                ExtractionVersion = buildCache.ExtractionVersion,
                CachedAt = buildCache.CachedAt,
                Title = buildCache.Metadata.Title,
                MetaDescription = buildCache.Metadata.Description,
                MetaCanonicalUrl = buildCache.Metadata.CanonicalUrl,
                MetaAuthor = buildCache.Metadata.Author,
                MetaPublishedDate = buildCache.Metadata.PublishedDate,
                MetaFaviconUrl = buildCache.Metadata.FaviconUrl,
                Links = buildCache.Links.Select(l => new PersistedLinkInfo
                {
                    Url = l.Url,
                    DisplayText = l.DisplayText,
                    Type = (int)l.Type,
                    ImportanceScore = l.ImportanceScore,
                    AriaLabel = l.AriaLabel,
                    ParentSelector = l.ParentSelector,
                    Author = l.Author,
                    PublishedDate = l.PublishedDate,
                    SectionTitle = l.SectionTitle,
                    IsFromImageAlt = l.IsFromImageAlt,
                    HeaderType = (int)l.HeaderType,
                    IsExternal = l.IsExternal,
                    IsSponsored = l.IsSponsored,
                    Geometry = l.Geometry?.ToAttributeString(),
                }).ToList(),
            };

            if (buildCache.ReadableContent != null)
            {
                persisted.ReadableTitle = buildCache.ReadableContent.Title;
                persisted.ReadableAuthor = buildCache.ReadableContent.Author;
                persisted.ReadablePublishedDate = buildCache.ReadableContent.PublishedDate;
                persisted.ReadableCleanedText = buildCache.ReadableContent.CleanedText;
                persisted.ReadableParagraphs = buildCache.ReadableContent.Paragraphs.ToList();
                persisted.ReadableIsPaywalled = buildCache.ReadableContent.IsPaywalled;
                persisted.ReadableHeadingIndexes = buildCache.ReadableContent.HeadingIndexes.Count > 0
                    ? buildCache.ReadableContent.HeadingIndexes.Order().ToList()
                    : null;
            }

            if (buildCache.HierarchyConfig != null)
            {
                persisted.HierarchyDomain = buildCache.HierarchyConfig.Domain;
                persisted.HierarchyUrlPattern = buildCache.HierarchyConfig.UrlPattern;
                persisted.HierarchySections = buildCache.HierarchyConfig.Sections.Select(s => new PersistedHierarchySection
                {
                    Name = s.Name,
                    SortOrder = s.SortOrder,
                    ParentSelectors = s.ParentSelectors.ToList(),
                    UrlPatterns = s.UrlPatterns.ToList(),
                    StartCollapsed = s.StartCollapsed,
                }).ToList();

                // workspace-5oe9.1: config-level exclude rules are top-level on
                // PersistedBuildCache (not per-section) so the durable
                // exclusion survives a build-cache rehydrate.
                persisted.HierarchyExcludeSelectors = buildCache.HierarchyConfig.ExcludeSelectors.ToList();
                persisted.HierarchyExcludeUrlPatterns = buildCache.HierarchyConfig.ExcludeUrlPatterns.ToList();

                // workspace-5oe9.6: persist Kind/Strategy so a rehydrated config
                // is honest about its origin (routing is Sections-first and
                // store-agnostic, but diagnostics + the configured-site summary
                // rely on these being accurate rather than defaulted).
                persisted.HierarchyKind = (int)buildCache.HierarchyConfig.Kind;
                persisted.HierarchyStrategy = buildCache.HierarchyConfig.Strategy;
                persisted.HierarchyVersion = buildCache.HierarchyConfig.Version;
            }

            var json = JsonSerializer.Serialize(persisted, JsonOptions);
            var filePath = GetBuildCacheFilePath(normalizedUrl);
            var tmpPath = filePath + ".tmp";

            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist build cache for {Url}", normalizedUrl);
        }
    }

    /// <summary>
    /// Loads all build cache entries from disk, filtering out expired entries.
    /// Expired or unreadable files are deleted during load.
    /// </summary>
    public Dictionary<string, PageBuildCache> LoadAllBuildCaches(int ttlSeconds = 57600)
    {
        var results = new Dictionary<string, PageBuildCache>();

        if (!Directory.Exists(_cacheDirectory))
        {
            return results;
        }

        foreach (var filePath in Directory.EnumerateFiles(_cacheDirectory, "*.build.json"))
        {
            try
            {
                var json = File.ReadAllText(filePath);
                var persisted = JsonSerializer.Deserialize<PersistedBuildCache>(json, JsonOptions);
                if (persisted == null)
                {
                    File.Delete(filePath);
                    continue;
                }

                // workspace-5zta: cache files written before the upstream
                // normalization landed (or by code paths that bypassed it) may
                // contain raw HTML entities like "&nbsp;". Run every visible
                // text field through NormalizeDisplayText on read so the link
                // list never renders an unencoded entity, regardless of when
                // the cache entry was produced.
                var links = persisted.Links.Select(l => new LinkInfo
                {
                    Url = l.Url,
                    DisplayText = TextNormalizer.NormalizeDisplayText(l.DisplayText),
                    Type = (LinkType)l.Type,
                    ImportanceScore = l.ImportanceScore,
                    AriaLabel = l.AriaLabel,
                    ParentSelector = l.ParentSelector,
                    Author = l.Author is null ? null : TextNormalizer.NormalizeDisplayText(l.Author),
                    PublishedDate = l.PublishedDate,
                    SectionTitle = l.SectionTitle is null ? null : TextNormalizer.NormalizeDisplayText(l.SectionTitle),
                    IsFromImageAlt = l.IsFromImageAlt,
                    HeaderType = (HeaderType)l.HeaderType,
                    IsExternal = l.IsExternal,
                    IsSponsored = l.IsSponsored,
                    Geometry = LinkGeometry.Parse(l.Geometry),
                }).ToList();

                var metadata = new PageMetadata
                {
                    Title = persisted.Title ?? string.Empty,
                    Description = persisted.MetaDescription,
                    CanonicalUrl = persisted.MetaCanonicalUrl,
                    Author = persisted.MetaAuthor,
                    PublishedDate = persisted.MetaPublishedDate,
                    FaviconUrl = persisted.MetaFaviconUrl,
                };

                SiteHierarchyConfig? hierarchyConfig = null;
                if (persisted.HierarchySections is { Count: > 0 })
                {
                    hierarchyConfig = new SiteHierarchyConfig
                    {
                        Domain = persisted.HierarchyDomain ?? string.Empty,
                        UrlPattern = persisted.HierarchyUrlPattern ?? string.Empty,
                        CreatedAt = persisted.CachedAt,
                        ModelVersion = "disk-cache",
                        Sections = persisted.HierarchySections.Select(s => new HierarchySection
                        {
                            Name = s.Name,
                            SortOrder = s.SortOrder,
                            ParentSelectors = s.ParentSelectors,
                            UrlPatterns = s.UrlPatterns,
                            StartCollapsed = s.StartCollapsed,
                        }).ToList(),

                        // workspace-5oe9.1: restore the durable exclude rules so
                        // a build-cache rehydrate keeps hiding ads/promos.
                        ExcludeSelectors = persisted.HierarchyExcludeSelectors ?? new List<string>(),
                        ExcludeUrlPatterns = persisted.HierarchyExcludeUrlPatterns ?? new List<string>(),

                        // workspace-5oe9.6: restore Kind/Strategy/Version (older
                        // cache files predate these — default to the prior
                        // disk-cache shape).
                        Kind = persisted.HierarchyKind is { } k ? (LayoutKind)k : LayoutKind.AiHierarchical,
                        Strategy = persisted.HierarchyStrategy,
                        Version = persisted.HierarchyVersion is { } v ? v : 1,
                    };
                }

                ReadableContent? readableContent = null;
                if (!string.IsNullOrEmpty(persisted.ReadableCleanedText)
                    && persisted.ReadableParagraphs is { Count: > 0 })
                {
                    // Section headings found in the page as it was laid out stay headings.
                    readableContent = persisted.ReadableHeadingIndexes is { Count: > 0 } headings
                        ? ReadableContent.CreateWithHeadings(
                            persisted.ReadableTitle ?? metadata.Title ?? "Untitled",
                            persisted.ReadableParagraphs,
                            headings,
                            persisted.ReadableAuthor,
                            persisted.ReadablePublishedDate,
                            persisted.ReadableIsPaywalled)
                        : ReadableContent.Create(
                            persisted.ReadableTitle ?? metadata.Title ?? "Untitled",
                            persisted.ReadableCleanedText,
                            persisted.ReadableParagraphs,
                            persisted.ReadableAuthor,
                            persisted.ReadablePublishedDate,
                            persisted.ReadableIsPaywalled);
                }

                var buildCache = new PageBuildCache
                {
                    Links = links,
                    HierarchyConfig = hierarchyConfig,
                    ReadableContent = readableContent,
                    Metadata = metadata,
                    FinalUrl = persisted.FinalUrl ?? string.Empty,
                    Classification = (PageClassification)persisted.Classification,
                    ClassificationVersion = persisted.ClassificationVersion,
                    ExtractionVersion = persisted.ExtractionVersion,
                    CachedAt = persisted.CachedAt,
                };

                // Skip expired build cache entries
                var age = DateTime.UtcNow - buildCache.CachedAt;
                if (age.TotalSeconds > ttlSeconds)
                {
                    _logger.LogDebug("Skipping expired build cache (age={AgeHours:F1}h): {Url}", age.TotalHours, persisted.FinalUrl);
                    File.Delete(filePath);
                    continue;
                }

                // Key by the persisted request-URL key; files written before it was stored
                // fall back to the normalized FinalUrl.
                var key = !string.IsNullOrEmpty(persisted.NormalizedUrl)
                    ? persisted.NormalizedUrl
                    : UrlNormalizer.Normalize(persisted.FinalUrl ?? string.Empty);
                if (!string.IsNullOrEmpty(key))
                {
                    results[key] = buildCache;
                }
            }
            catch (JsonException ex)
            {
                // A file that does not parse never will, and nothing else removes it: these
                // files are outside the size limit, and only an expired one that parses is
                // deleted above.
                _logger.LogDebug(ex, "Removing unreadable build cache {Path}", filePath);
                try
                {
                    File.Delete(filePath);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load build cache from {Path}", filePath);
            }
        }

        _logger.LogInformation("Loaded {Count} build cache entries from disk", results.Count);
        return results;
    }

    /// <summary>
    /// Evicts oldest cache files (by last write time) until total disk usage
    /// is within <see cref="_maxDiskSizeBytes"/>. No-op when the limit is 0 (disabled).
    /// </summary>
    internal void EnforceSizeLimit()
    {
        if (_maxDiskSizeBytes <= 0 || !Directory.Exists(_cacheDirectory))
        {
            return;
        }

        try
        {
            var files = new DirectoryInfo(_cacheDirectory)
                .GetFiles("*.json")
                .Where(f => !f.Name.EndsWith(".build.json", StringComparison.OrdinalIgnoreCase))
                .Select(f => new { File = f, f.Length, f.LastWriteTimeUtc })
                .OrderBy(f => f.LastWriteTimeUtc)
                .ToList();

            var totalSize = files.Sum(f => f.Length);

            var evicted = 0;
            while (totalSize > _maxDiskSizeBytes && evicted < files.Count)
            {
                var oldest = files[evicted];
                try
                {
                    oldest.File.Delete();
                    totalSize -= oldest.Length;
                    evicted++;
                }
                catch
                {
                    // Best effort eviction; skip files that can't be deleted
                    evicted++;
                }
            }

            if (evicted > 0)
            {
                _logger.LogInformation(
                    "Disk cache eviction: removed {Count} oldest files, total size now {Size} bytes (limit: {Limit} bytes)",
                    evicted,
                    totalSize,
                    _maxDiskSizeBytes);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enforce disk cache size limit");
        }
    }

    internal string GetFilePath(string normalizedUrl)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl));
        var fileName = Convert.ToHexString(hash).ToLowerInvariant() + ".json";
        return Path.Combine(_cacheDirectory, fileName);
    }

    internal string GetBuildCacheFilePath(string normalizedUrl)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl));
        var fileName = Convert.ToHexString(hash).ToLowerInvariant() + ".build.json";
        return Path.Combine(_cacheDirectory, fileName);
    }

    private void EnsureDirectoryExists()
    {
        Directory.CreateDirectory(_cacheDirectory);
    }

    /// <summary>
    /// Flat DTO for JSON serialization, decoupled from domain types for version resilience.
    /// </summary>
    internal sealed class PersistedCacheEntry
    {
        public string RequestUrl { get; set; } = string.Empty;

        public string FinalUrl { get; set; } = string.Empty;

        public string NormalizedUrl { get; set; } = string.Empty;

        public string Html { get; set; } = string.Empty;

        public int StatusCode { get; set; }

        public int FetchMethod { get; set; }

        public string? Title { get; set; }

        public string? Description { get; set; }

        public string? CanonicalUrl { get; set; }

        public string? Author { get; set; }

        public DateTime? PublishedDate { get; set; }

        public string? FaviconUrl { get; set; }

        public DateTime CachedAtUtc { get; set; }

        public DateTime ExpiresAtUtc { get; set; }

        public DateTime LastAccessedAtUtc { get; set; }

        public long SizeBytes { get; set; }
    }

    internal sealed class PersistedBuildCache
    {
        // Normalized request URL this build cache is keyed under. Null for files written before it was stored.
        public string? NormalizedUrl { get; set; }

        public string? FinalUrl { get; set; }

        public int Classification { get; set; }

        public int ClassificationVersion { get; set; }

        // workspace-romy.9: 0 for legacy files -> rejected by the extraction gate.
        public int ExtractionVersion { get; set; }

        public DateTime CachedAt { get; set; }

        public string? Title { get; set; }

        public string? MetaDescription { get; set; }

        public string? MetaCanonicalUrl { get; set; }

        public string? MetaAuthor { get; set; }

        public DateTime? MetaPublishedDate { get; set; }

        public string? MetaFaviconUrl { get; set; }

        public List<PersistedLinkInfo> Links { get; set; } = [];

        public string? HierarchyDomain { get; set; }

        public string? HierarchyUrlPattern { get; set; }

        public List<PersistedHierarchySection>? HierarchySections { get; set; }

        // workspace-5oe9.1: config-level durable exclude rules (top-level, not
        // per-section). Nullable so cache files written before this field
        // deserialize cleanly to empty lists.
        public List<string>? HierarchyExcludeSelectors { get; set; }

        public List<string>? HierarchyExcludeUrlPatterns { get; set; }

        // workspace-5oe9.6: strategy identity (nullable so older cache files
        // load cleanly).
        public int? HierarchyKind { get; set; }

        public string? HierarchyStrategy { get; set; }

        public int? HierarchyVersion { get; set; }

        // ReadableContent fields (article text for reader view)
        public string? ReadableTitle { get; set; }

        public string? ReadableAuthor { get; set; }

        public DateTime? ReadablePublishedDate { get; set; }

        public string? ReadableCleanedText { get; set; }

        public List<string>? ReadableParagraphs { get; set; }

        public bool ReadableIsPaywalled { get; set; }

        // Which paragraphs are section headings; absent when none are.
        public List<int>? ReadableHeadingIndexes { get; set; }
    }

    internal sealed class PersistedLinkInfo
    {
        public string Url { get; set; } = string.Empty;

        public string DisplayText { get; set; } = string.Empty;

        public int Type { get; set; }

        public int ImportanceScore { get; set; }

        public string? AriaLabel { get; set; }

        public string? ParentSelector { get; set; }

        public string? Author { get; set; }

        public DateTime? PublishedDate { get; set; }

        public string? SectionTitle { get; set; }

        public bool IsFromImageAlt { get; set; }

        public int HeaderType { get; set; }

        // workspace-romy.9: these signals were silently dropped on restore —
        // losing IsExternal broke aggregator detection on every cache hit.
        public bool IsExternal { get; set; }

        public bool IsSponsored { get; set; }

        // Compact LinkGeometry attribute form ("x,y,w,h,fs,fw,fold") or null.
        public string? Geometry { get; set; }
    }

    internal sealed class PersistedHierarchySection
    {
        public string Name { get; set; } = string.Empty;

        public int SortOrder { get; set; }

        public List<string> ParentSelectors { get; set; } = [];

        public List<string> UrlPatterns { get; set; } = [];

        public bool StartCollapsed { get; set; }
    }
}
