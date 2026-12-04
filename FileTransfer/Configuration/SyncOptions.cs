internal enum WatcherMode
{
    Auto,
    On,
    Off
}

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
internal sealed class SyncOptions
{
    public const string RulesSectionName = "Rules";
    public const string DefaultRuleId = "default";
    public const int DefaultReconciliationIntervalMs = 60000;
    public const int NetworkPollingReconciliationIntervalMs = 15000;

    public string RuleId { get; set; } = DefaultRuleId;
    public string RuntimeId { get; set; } = string.Empty;
    public string SourceRoot { get; set; } = string.Empty;
    public string[] TargetRoots { get; set; } = Array.Empty<string>();
    public TargetMode TargetMode { get; set; } = TargetMode.FirstAvailable;
    public string[] FileExtensions { get; set; } = new[] { "tif", "tiff" };
    public string FileNamePrefix { get; set; } = string.Empty;
    public bool IncludeSubdirectories { get; set; } = true;
    public bool OverwriteExisting { get; set; } = true;
    public bool DeleteSourceAfterCopy { get; set; }
    public bool SkipInitialScan { get; set; } = true;
    public ComparisonMode ComparisonMode { get; set; } = ComparisonMode.LengthAndTimestamp;
    public ReadySignalOptions ReadySignal { get; set; } = new();
    public WatchEventOptions WatchEvents { get; set; } = new();
    public List<PathRule> PathRules { get; set; } = new();

    public int BufferSize { get; set; } = 0;
    public int CopyBufferSize { get; set; } = 262144;
    public int HashBufferSize { get; set; } = 262144;
    public int WatcherInternalBufferSize { get; set; } = 65536;
    public int ReconciliationIntervalMs { get; set; } = DefaultReconciliationIntervalMs;
    public int MaxReconciliationFilesPerRun { get; set; } = 10000;
    public int MaxReconciliationDurationMs { get; set; } = 30000;
    public int MaxParallelTransfers { get; set; } = 4;
    public int InitialRetryDelayMs { get; set; } = 200;
    public int MaxRetryDelayMs { get; set; } = 3000;
    public int OperationTimeoutMs { get; set; } = 300000;
    public bool BackupDeletedTargetsToTrash { get; set; }
    public string[]? NotifyFilters { get; set; }

    public int IoTimeoutMs { get; set; } = 15000;
    public int CopyStallTimeoutMs { get; set; } = 30000;
    public int MaxAbandonedPerEndpoint { get; set; } = 4;
    public int ReconcileHardTimeoutMs { get; set; } = 120000;
    public long TmpMaxAgeMs { get; set; } = 0;
    public int CoalesceMs { get; set; } = 500;
    public int MaxAttemptsPerPath { get; set; } = 20;
    public bool VerifyAfterCopy { get; set; }
    public WatcherMode Watcher { get; set; } = WatcherMode.Auto;

    internal bool ReconciliationIntervalExplicit { get; set; }
    internal List<string> DeprecatedKeys { get; set; } = new();

    public string RuntimeKey => RuntimeId;

    public long GetEffectiveTmpMaxAgeMs() =>
        TmpMaxAgeMs > 0
            ? TmpMaxAgeMs
            : Math.Max(600_000L, Math.Max(1000L, CopyStallTimeoutMs) * 2L);

    public static IReadOnlyList<SyncOptions> LoadFromConfiguration(IConfiguration configuration)
    {
        var rulesSection = configuration.GetSection(RulesSectionName);
        if (!rulesSection.Exists())
        {
            return Array.Empty<SyncOptions>();
        }

        var expanded = new List<SyncOptions>();
        var index = 0;
        foreach (var child in rulesSection.GetChildren())
        {
            var rule = SyncRuleOptions.FromConfiguration(child, index++);
            if (!rule.Enabled)
            {
                continue;
            }

            expanded.AddRange(rule.Expand());
        }

        return expanded;
    }

    public static SyncOptions FromConfiguration(IConfiguration configuration)
    {
        return LoadFromConfiguration(configuration).FirstOrDefault()?.Clone() ?? new SyncOptions();
    }

    public bool TryPrepare(ILogger logger, PathTemplateRenderer templateRenderer, out SyncOptions prepared)
    {
        prepared = Clone();
        prepared.ApplyDefaults();

        foreach (var deprecatedKey in prepared.DeprecatedKeys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "Rule {RuleId}: configuration key '{Key}' is deprecated and ignored.",
                prepared.RuleId,
                deprecatedKey);
        }

        if (prepared.ComparisonMode == ComparisonMode.Hash)
        {
            logger.LogWarning(
                "Rule {RuleId}: verificationMode 'Hash' has been removed for performance; downgrading to 'LengthAndTimestamp'.",
                prepared.RuleId);
            prepared.ComparisonMode = ComparisonMode.LengthAndTimestamp;
        }

        if (!prepared.OverwriteExisting && prepared.DeleteSourceAfterCopy)
        {
            logger.LogError("Rule {RuleId}: OverwriteExisting=false cannot be combined with DeleteSourceAfterCopy=true.", prepared.RuleId);
            return false;
        }

        if (!prepared.ValidateRequiredValues(logger) ||
            !prepared.TryNormalizePaths(logger) ||
            !prepared.ValidatePathRules(logger, templateRenderer))
        {
            return false;
        }

        if (PathHelper.PathsOverlap(prepared.SourceRoot, prepared.TargetRoots))
        {
            logger.LogError(LogText.Get("RuleSourceTargetOverlap"), prepared.RuleId, prepared.SourceRoot, prepared.TargetRoots);
            return false;
        }

        return true;
    }

    public SyncOptions Clone() => new()
    {
        RuleId = RuleId,
        RuntimeId = RuntimeId,
        SourceRoot = SourceRoot,
        TargetRoots = TargetRoots?.ToArray() ?? Array.Empty<string>(),
        TargetMode = TargetMode,
        FileExtensions = FileExtensions?.ToArray() ?? Array.Empty<string>(),
        FileNamePrefix = FileNamePrefix,
        IncludeSubdirectories = IncludeSubdirectories,
        OverwriteExisting = OverwriteExisting,
        DeleteSourceAfterCopy = DeleteSourceAfterCopy,
        SkipInitialScan = SkipInitialScan,
        ComparisonMode = ComparisonMode,
        ReadySignal = ReadySignal?.Clone() ?? new ReadySignalOptions(),
        WatchEvents = WatchEvents?.Clone() ?? new WatchEventOptions(),
        PathRules = PathRules?.Select(rule => rule.Clone()).ToList() ?? new List<PathRule>(),
        BufferSize = BufferSize,
        CopyBufferSize = CopyBufferSize,
        HashBufferSize = HashBufferSize,
        WatcherInternalBufferSize = WatcherInternalBufferSize,
        ReconciliationIntervalMs = ReconciliationIntervalMs,
        MaxReconciliationFilesPerRun = MaxReconciliationFilesPerRun,
        MaxReconciliationDurationMs = MaxReconciliationDurationMs,
        MaxParallelTransfers = MaxParallelTransfers,
        InitialRetryDelayMs = InitialRetryDelayMs,
        MaxRetryDelayMs = MaxRetryDelayMs,
        OperationTimeoutMs = OperationTimeoutMs,
        BackupDeletedTargetsToTrash = BackupDeletedTargetsToTrash,
        NotifyFilters = NotifyFilters?.ToArray(),
        IoTimeoutMs = IoTimeoutMs,
        CopyStallTimeoutMs = CopyStallTimeoutMs,
        MaxAbandonedPerEndpoint = MaxAbandonedPerEndpoint,
        ReconcileHardTimeoutMs = ReconcileHardTimeoutMs,
        TmpMaxAgeMs = TmpMaxAgeMs,
        CoalesceMs = CoalesceMs,
        MaxAttemptsPerPath = MaxAttemptsPerPath,
        VerifyAfterCopy = VerifyAfterCopy,
        Watcher = Watcher,
        ReconciliationIntervalExplicit = ReconciliationIntervalExplicit,
        DeprecatedKeys = DeprecatedKeys?.ToList() ?? new List<string>()
    };

    public void ApplyDefaults()
    {
        RuleId = string.IsNullOrWhiteSpace(RuleId) ? DefaultRuleId : RuleId.Trim();
        RuntimeId = string.IsNullOrWhiteSpace(RuntimeId) || (string.Equals(RuntimeId.Trim(), DefaultRuleId, StringComparison.OrdinalIgnoreCase) && !string.Equals(RuleId, DefaultRuleId, StringComparison.OrdinalIgnoreCase)) ? RuleId : RuntimeId.Trim();
        TargetRoots ??= Array.Empty<string>();
        FileExtensions ??= Array.Empty<string>();
        ReadySignal ??= new ReadySignalOptions();
        ReadySignal.ApplyDefaults();
        WatchEvents ??= new WatchEventOptions();
        PathRules ??= new List<PathRule>();
        DeprecatedKeys ??= new List<string>();

        CopyBufferSize = CopyBufferSize > 0 ? CopyBufferSize : 262144;
        HashBufferSize = HashBufferSize > 0 ? HashBufferSize : CopyBufferSize;
        WatcherInternalBufferSize = WatcherInternalBufferSize > 0 ? WatcherInternalBufferSize : 65536;
        BufferSize = CopyBufferSize;
        MaxParallelTransfers = Math.Max(1, MaxParallelTransfers);
        InitialRetryDelayMs = InitialRetryDelayMs > 0 ? InitialRetryDelayMs : 200;
        MaxRetryDelayMs = MaxRetryDelayMs > InitialRetryDelayMs ? MaxRetryDelayMs : InitialRetryDelayMs * 4;
        OperationTimeoutMs = OperationTimeoutMs > 0 ? OperationTimeoutMs : 300000;
        ReconciliationIntervalMs = ReconciliationIntervalMs > 0 ? ReconciliationIntervalMs : DefaultReconciliationIntervalMs;
        MaxReconciliationFilesPerRun = MaxReconciliationFilesPerRun > 0 ? MaxReconciliationFilesPerRun : 10000;
        MaxReconciliationDurationMs = MaxReconciliationDurationMs > 0 ? MaxReconciliationDurationMs : 30000;

        IoTimeoutMs = IoTimeoutMs > 0 ? IoTimeoutMs : 15000;
        CopyStallTimeoutMs = CopyStallTimeoutMs > 0 ? CopyStallTimeoutMs : 30000;
        MaxAbandonedPerEndpoint = Math.Max(1, MaxAbandonedPerEndpoint);
        ReconcileHardTimeoutMs = ReconcileHardTimeoutMs > 0 ? ReconcileHardTimeoutMs : 120000;
        CoalesceMs = CoalesceMs >= 0 ? CoalesceMs : 500;
        MaxAttemptsPerPath = Math.Max(1, MaxAttemptsPerPath);
    }

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(RuleId))
        {
            yield return LogText.Get("RuleIdMissing");
        }

        if (string.IsNullOrWhiteSpace(SourceRoot))
        {
            yield return LogText.Get("RuleSourceMissing").Replace("{RuleId}", RuleId, StringComparison.Ordinal);
        }

        if (TargetRoots is not { Length: > 0 } || TargetRoots.Any(string.IsNullOrWhiteSpace))
        {
            yield return LogText.Get("RuleTargetsMissing").Replace("{RuleId}", RuleId, StringComparison.Ordinal);
        }
    }

    private bool ValidateRequiredValues(ILogger logger)
    {
        var valid = true;
        foreach (var error in Validate())
        {
            logger.LogError(error);
            valid = false;
        }

        return valid;
    }

    private bool TryNormalizePaths(ILogger logger)
    {
        if (!PathHelper.TryGetFullPath(SourceRoot, out var normalizedSource, out var error))
        {
            logger.LogError(error, LogText.Get("RuleSourceNormalizeFailed"), RuleId, SourceRoot);
            return false;
        }

        SourceRoot = normalizedSource;
        RuntimeId = BuildRuntimeId(RuleId, SourceRoot, RuntimeId);
        var normalizedTargets = new List<string>(TargetRoots.Length);
        var seenTargets = new HashSet<string>(PathKeyComparer.Comparer);

        for (var i = 0; i < TargetRoots.Length; i++)
        {
            if (!PathHelper.TryGetFullPath(TargetRoots[i], out var normalizedTarget, out error))
            {
                logger.LogError(error, LogText.Get("RuleTargetNormalizeFailed"), RuleId, TargetRoots[i]);
                return false;
            }

            if (seenTargets.Add(normalizedTarget))
            {
                normalizedTargets.Add(normalizedTarget);
            }
        }

        TargetRoots = normalizedTargets.ToArray();
        return true;
    }

    private bool ValidatePathRules(ILogger logger, PathTemplateRenderer templateRenderer)
    {
        foreach (var rule in PathRules)
        {
            if (!rule.TryValidate(logger, templateRenderer))
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildRuntimeId(string ruleId, string sourceRoot, string currentRuntimeId)
    {
        if (!currentRuntimeId.Contains("#source:", StringComparison.Ordinal))
        {
            return currentRuntimeId;
        }

        var sourceHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sourceRoot))).ToLowerInvariant()[..12];
        return $"{ruleId}#source:{sourceHash}";
    }

    private static string[] ReadArray(IConfiguration section, string name)
    {
        var valueSection = section.GetSection(name);
        var values = valueSection.GetChildren()
            .Select(child => child.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .ToArray();

        if (values.Length > 0)
        {
            return values;
        }

        var scalar = section[name];
        return string.IsNullOrWhiteSpace(scalar)
            ? Array.Empty<string>()
            : new[] { scalar.Trim() };
    }

    private static string[] ReadArrayOrDefault(IConfiguration section, string name, string[] defaultValue)
    {
        var valueSection = section.GetSection(name);
        return valueSection.Exists() || !string.IsNullOrWhiteSpace(section[name])
            ? ReadArray(section, name)
            : defaultValue.ToArray();
    }

    private static void ReadBool(IConfiguration section, string name, Action<bool> apply)
    {
        if (bool.TryParse(section[name], out var value))
        {
            apply(value);
        }
    }

    private static void ReadInt(IConfiguration section, string name, Action<int> apply)
    {
        if (int.TryParse(section[name], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0)
        {
            apply(value);
        }
    }

    private static void ReadNonNegativeInt(IConfiguration section, string name, Action<int> apply)
    {
        if (int.TryParse(section[name], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0)
        {
            apply(value);
        }
    }

    private static void ReadLong(IConfiguration section, string name, Action<long> apply)
    {
        if (long.TryParse(section[name], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0)
        {
            apply(value);
        }
    }

    private static void ReadEnum<T>(IConfiguration section, string name, Action<T> apply) where T : struct
    {
        if (Enum.TryParse<T>(section[name], true, out var value))
        {
            apply(value);
        }
    }

    private static void ReadComparisonMode(IConfiguration section, Action<ComparisonMode> apply)
    {
        var raw = section["VerificationMode"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = section[nameof(ComparisonMode)];
        }

        if (string.Equals(raw, "Metadata", StringComparison.OrdinalIgnoreCase))
        {
            apply(ComparisonMode.LengthAndTimestamp);
            return;
        }

        if (Enum.TryParse<ComparisonMode>(raw, true, out var value))
        {
            apply(value);
        }
    }

    private static bool HasExplicitKey(IConfiguration section, string name) =>
        !string.IsNullOrWhiteSpace(section[name]) || section.GetSection(name).GetChildren().Any();

    private static List<PathRule> ReadPathRules(IConfigurationSection section)
    {
        if (!section.Exists())
        {
            return new List<PathRule>();
        }

        var rules = new List<PathRule>();
        foreach (var child in section.GetChildren())
        {
            var rule = new PathRule
            {
                RegexTimeoutMs = int.TryParse(child[nameof(PathRule.RegexTimeoutMs)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var regexTimeoutMs) && regexTimeoutMs > 0 ? regexTimeoutMs : 500,
                MatchPattern = child[nameof(PathRule.MatchPattern)]?.Trim() ?? string.Empty,
                TargetTemplate = child[nameof(PathRule.TargetTemplate)]?.Trim() ?? string.Empty
            };

            ReadBool(child, nameof(PathRule.Ignore), value => rule.Ignore = value);
            if (rule.HasConfiguration)
            {
                rules.Add(rule);
            }
        }

        return rules;
    }

    private sealed class SyncRuleOptions
    {
        public string Id { get; init; } = string.Empty;
        public bool Enabled { get; init; } = true;
        public string[] SourceRoots { get; init; } = Array.Empty<string>();
        public string[] TargetRoots { get; init; } = Array.Empty<string>();
        public TargetMode TargetMode { get; init; } = TargetMode.FirstAvailable;
        public string[] FileExtensions { get; init; } = Array.Empty<string>();
        public string FileNamePrefix { get; init; } = string.Empty;
        public bool IncludeSubdirectories { get; init; } = true;
        public bool OverwriteExisting { get; init; } = true;
        public bool DeleteSourceAfterCopy { get; init; }
        public bool SkipInitialScan { get; init; } = true;
        public ComparisonMode ComparisonMode { get; init; } = ComparisonMode.LengthAndTimestamp;
        public ReadySignalOptions ReadySignal { get; init; } = new();
        public WatchEventOptions WatchEvents { get; init; } = new();
        public List<PathRule> PathRules { get; init; } = new();
        public int BufferSize { get; init; } = 0;
        public int CopyBufferSize { get; init; } = 262144;
        public int HashBufferSize { get; init; } = 262144;
        public int WatcherInternalBufferSize { get; init; } = 65536;
        public int ReconciliationIntervalMs { get; init; } = DefaultReconciliationIntervalMs;
        public int MaxReconciliationFilesPerRun { get; init; } = 10000;
        public int MaxReconciliationDurationMs { get; init; } = 30000;
        public int MaxParallelTransfers { get; init; } = 4;
        public int InitialRetryDelayMs { get; init; } = 200;
        public int MaxRetryDelayMs { get; init; } = 3000;
        public int OperationTimeoutMs { get; init; } = 300000;
        public bool BackupDeletedTargetsToTrash { get; init; }
        public string[]? NotifyFilters { get; init; }
        public int IoTimeoutMs { get; init; } = 15000;
        public int CopyStallTimeoutMs { get; init; } = 30000;
        public int MaxAbandonedPerEndpoint { get; init; } = 4;
        public int ReconcileHardTimeoutMs { get; init; } = 120000;
        public long TmpMaxAgeMs { get; init; } = 0;
        public int CoalesceMs { get; init; } = 500;
        public int MaxAttemptsPerPath { get; init; } = 20;
        public bool VerifyAfterCopy { get; init; }
        public WatcherMode Watcher { get; init; } = WatcherMode.Auto;
        public bool ReconciliationIntervalExplicit { get; init; }
        public List<string> DeprecatedKeys { get; init; } = new();

        public static SyncRuleOptions FromConfiguration(IConfigurationSection section, int index)
        {
            var deprecated = new List<string>();
            if (HasExplicitKey(section, nameof(BufferSize))) deprecated.Add("bufferSize");
            if (HasExplicitKey(section, nameof(HashBufferSize))) deprecated.Add("hashBufferSize");
            if (HasExplicitKey(section, nameof(WatcherInternalBufferSize))) deprecated.Add("watcherInternalBufferSize");
            if (HasExplicitKey(section, nameof(NotifyFilters))) deprecated.Add("notifyFilters");
            if (HasExplicitKey(section, nameof(OperationTimeoutMs))) deprecated.Add("operationTimeoutMs");
            if (HasExplicitKey(section, nameof(VerifyAfterCopy))) deprecated.Add("verifyAfterCopy");
            var readySection = section.GetSection(nameof(ReadySignal));
            if (readySection.Exists() && HasExplicitKey(readySection, nameof(ReadySignalOptions.RequireReadable)))
            {
                deprecated.Add("readySignal.requireReadable");
            }

            var options = new SyncRuleOptionsBuilder
            {
                Id = section[nameof(Id)]?.Trim() is { Length: > 0 } id ? id : $"rule-{index + 1}",
                SourceRoots = ReadArray(section, nameof(SourceRoots)),
                TargetRoots = ReadArray(section, nameof(TargetRoots)),
                FileExtensions = ReadArrayOrDefault(section, nameof(FileExtensions), Array.Empty<string>()),
                FileNamePrefix = section[nameof(FileNamePrefix)]?.Trim() ?? string.Empty,
                PathRules = ReadPathRules(section.GetSection(nameof(PathRules))),
                DeprecatedKeys = deprecated,
                ReconciliationIntervalExplicit = HasExplicitKey(section, nameof(ReconciliationIntervalMs))
            };

            var singleSourceRoot = section[nameof(SyncOptions.SourceRoot)]?.Trim();
            if (options.SourceRoots.Length == 0 && !string.IsNullOrWhiteSpace(singleSourceRoot))
            {
                options.SourceRoots = new[] { singleSourceRoot };
            }

            ReadBool(section, nameof(Enabled), value => options.Enabled = value);
            ReadBool(section, nameof(IncludeSubdirectories), value => options.IncludeSubdirectories = value);
            ReadBool(section, nameof(OverwriteExisting), value => options.OverwriteExisting = value);
            ReadBool(section, nameof(DeleteSourceAfterCopy), value => options.DeleteSourceAfterCopy = value);
            ReadBool(section, nameof(SkipInitialScan), value => options.SkipInitialScan = value);
            ReadInt(section, nameof(CopyBufferSize), value => options.CopyBufferSize = value);
            ReadInt(section, nameof(ReconciliationIntervalMs), value => options.ReconciliationIntervalMs = value);
            ReadInt(section, nameof(MaxReconciliationFilesPerRun), value => options.MaxReconciliationFilesPerRun = value);
            ReadInt(section, nameof(MaxReconciliationDurationMs), value => options.MaxReconciliationDurationMs = value);
            ReadInt(section, nameof(MaxParallelTransfers), value => options.MaxParallelTransfers = value);
            ReadInt(section, nameof(InitialRetryDelayMs), value => options.InitialRetryDelayMs = value);
            ReadInt(section, nameof(MaxRetryDelayMs), value => options.MaxRetryDelayMs = value);
            ReadBool(section, nameof(BackupDeletedTargetsToTrash), value => options.BackupDeletedTargetsToTrash = value);
            ReadEnum<TargetMode>(section, nameof(TargetMode), value => options.TargetMode = value);
            ReadComparisonMode(section, value => options.ComparisonMode = value);

            ReadInt(section, nameof(IoTimeoutMs), value => options.IoTimeoutMs = value);
            ReadInt(section, nameof(CopyStallTimeoutMs), value => options.CopyStallTimeoutMs = value);
            ReadInt(section, nameof(MaxAbandonedPerEndpoint), value => options.MaxAbandonedPerEndpoint = value);
            ReadInt(section, nameof(ReconcileHardTimeoutMs), value => options.ReconcileHardTimeoutMs = value);
            ReadLong(section, nameof(TmpMaxAgeMs), value => options.TmpMaxAgeMs = value);
            ReadNonNegativeInt(section, nameof(CoalesceMs), value => options.CoalesceMs = value);
            ReadInt(section, nameof(MaxAttemptsPerPath), value => options.MaxAttemptsPerPath = value);
            ReadEnum<WatcherMode>(section, nameof(Watcher), value => options.Watcher = value);

            options.ReadySignal = ReadySignalOptions.FromConfiguration(readySection);
            options.WatchEvents = WatchEventOptions.FromConfiguration(section.GetSection(nameof(WatchEvents)));

            return options.Build();
        }

        public IEnumerable<SyncOptions> Expand()
        {
            var sourceRoots = SourceRoots.Length == 0 ? new[] { string.Empty } : SourceRoots;
            for (var i = 0; i < sourceRoots.Length; i++)
            {
                var expanded = new SyncOptions
                {
                    RuleId = Id,
                    RuntimeId = sourceRoots.Length == 1 ? Id : $"{Id}#source:{i + 1}",
                    SourceRoot = sourceRoots[i],
                    TargetRoots = TargetRoots.ToArray(),
                    TargetMode = TargetMode,
                    FileExtensions = FileExtensions.ToArray(),
                    FileNamePrefix = FileNamePrefix,
                    IncludeSubdirectories = IncludeSubdirectories,
                    OverwriteExisting = OverwriteExisting,
                    DeleteSourceAfterCopy = DeleteSourceAfterCopy,
                    SkipInitialScan = SkipInitialScan,
                    ComparisonMode = ComparisonMode,
                    ReadySignal = ReadySignal.Clone(),
                    WatchEvents = WatchEvents.Clone(),
                    PathRules = PathRules.Select(rule => rule.Clone()).ToList(),
                    BufferSize = BufferSize,
                    CopyBufferSize = CopyBufferSize,
                    HashBufferSize = HashBufferSize,
                    WatcherInternalBufferSize = WatcherInternalBufferSize,
                    ReconciliationIntervalMs = ReconciliationIntervalMs,
                    MaxReconciliationFilesPerRun = MaxReconciliationFilesPerRun,
                    MaxReconciliationDurationMs = MaxReconciliationDurationMs,
                    MaxParallelTransfers = MaxParallelTransfers,
                    InitialRetryDelayMs = InitialRetryDelayMs,
                    MaxRetryDelayMs = MaxRetryDelayMs,
                    OperationTimeoutMs = OperationTimeoutMs,
                    BackupDeletedTargetsToTrash = BackupDeletedTargetsToTrash,
                    NotifyFilters = NotifyFilters?.ToArray(),
                    IoTimeoutMs = IoTimeoutMs,
                    CopyStallTimeoutMs = CopyStallTimeoutMs,
                    MaxAbandonedPerEndpoint = MaxAbandonedPerEndpoint,
                    ReconcileHardTimeoutMs = ReconcileHardTimeoutMs,
                    TmpMaxAgeMs = TmpMaxAgeMs,
                    CoalesceMs = CoalesceMs,
                    MaxAttemptsPerPath = MaxAttemptsPerPath,
                    VerifyAfterCopy = VerifyAfterCopy,
                    Watcher = Watcher,
                    ReconciliationIntervalExplicit = ReconciliationIntervalExplicit,
                    DeprecatedKeys = DeprecatedKeys.ToList()
                };

                expanded.ApplyDefaults();
                yield return expanded;
            }
        }

        private sealed class SyncRuleOptionsBuilder
        {
            public string Id { get; set; } = string.Empty;
            public bool Enabled { get; set; } = true;
            public string[] SourceRoots { get; set; } = Array.Empty<string>();
            public string[] TargetRoots { get; set; } = Array.Empty<string>();
            public TargetMode TargetMode { get; set; } = TargetMode.FirstAvailable;
            public string[] FileExtensions { get; set; } = Array.Empty<string>();
            public string FileNamePrefix { get; set; } = string.Empty;
            public bool IncludeSubdirectories { get; set; } = true;
            public bool OverwriteExisting { get; set; } = true;
            public bool DeleteSourceAfterCopy { get; set; }
            public bool SkipInitialScan { get; set; } = true;
            public ComparisonMode ComparisonMode { get; set; } = ComparisonMode.LengthAndTimestamp;
            public ReadySignalOptions ReadySignal { get; set; } = new();
            public WatchEventOptions WatchEvents { get; set; } = new();
            public List<PathRule> PathRules { get; set; } = new();
            public int BufferSize { get; set; } = 0;
            public int CopyBufferSize { get; set; } = 262144;
            public int HashBufferSize { get; set; } = 262144;
            public int WatcherInternalBufferSize { get; set; } = 65536;
            public int ReconciliationIntervalMs { get; set; } = DefaultReconciliationIntervalMs;
            public int MaxReconciliationFilesPerRun { get; set; } = 10000;
            public int MaxReconciliationDurationMs { get; set; } = 30000;
            public int MaxParallelTransfers { get; set; } = 4;
            public int InitialRetryDelayMs { get; set; } = 200;
            public int MaxRetryDelayMs { get; set; } = 3000;
            public int OperationTimeoutMs { get; set; } = 300000;
            public bool BackupDeletedTargetsToTrash { get; set; }
            public string[]? NotifyFilters { get; set; }
            public int IoTimeoutMs { get; set; } = 15000;
            public int CopyStallTimeoutMs { get; set; } = 30000;
            public int MaxAbandonedPerEndpoint { get; set; } = 4;
            public int ReconcileHardTimeoutMs { get; set; } = 120000;
            public long TmpMaxAgeMs { get; set; } = 0;
            public int CoalesceMs { get; set; } = 500;
            public int MaxAttemptsPerPath { get; set; } = 20;
            public bool VerifyAfterCopy { get; set; }
            public WatcherMode Watcher { get; set; } = WatcherMode.Auto;
            public bool ReconciliationIntervalExplicit { get; set; }
            public List<string> DeprecatedKeys { get; set; } = new();

            public SyncRuleOptions Build() => new()
            {
                Id = Id,
                Enabled = Enabled,
                SourceRoots = SourceRoots,
                TargetRoots = TargetRoots,
                TargetMode = TargetMode,
                FileExtensions = FileExtensions,
                FileNamePrefix = FileNamePrefix,
                IncludeSubdirectories = IncludeSubdirectories,
                OverwriteExisting = OverwriteExisting,
                DeleteSourceAfterCopy = DeleteSourceAfterCopy,
                SkipInitialScan = SkipInitialScan,
                ComparisonMode = ComparisonMode,
                ReadySignal = ReadySignal,
                WatchEvents = WatchEvents,
                PathRules = PathRules,
                BufferSize = BufferSize,
                CopyBufferSize = CopyBufferSize,
                HashBufferSize = HashBufferSize,
                WatcherInternalBufferSize = WatcherInternalBufferSize,
                ReconciliationIntervalMs = ReconciliationIntervalMs,
                MaxReconciliationFilesPerRun = MaxReconciliationFilesPerRun,
                MaxReconciliationDurationMs = MaxReconciliationDurationMs,
                MaxParallelTransfers = MaxParallelTransfers,
                InitialRetryDelayMs = InitialRetryDelayMs,
                MaxRetryDelayMs = MaxRetryDelayMs,
                OperationTimeoutMs = OperationTimeoutMs,
                BackupDeletedTargetsToTrash = BackupDeletedTargetsToTrash,
                NotifyFilters = NotifyFilters,
                IoTimeoutMs = IoTimeoutMs,
                CopyStallTimeoutMs = CopyStallTimeoutMs,
                MaxAbandonedPerEndpoint = MaxAbandonedPerEndpoint,
                ReconcileHardTimeoutMs = ReconcileHardTimeoutMs,
                TmpMaxAgeMs = TmpMaxAgeMs,
                CoalesceMs = CoalesceMs,
                MaxAttemptsPerPath = MaxAttemptsPerPath,
                VerifyAfterCopy = VerifyAfterCopy,
                Watcher = Watcher,
                ReconciliationIntervalExplicit = ReconciliationIntervalExplicit,
                DeprecatedKeys = DeprecatedKeys
            };
        }
    }
}
