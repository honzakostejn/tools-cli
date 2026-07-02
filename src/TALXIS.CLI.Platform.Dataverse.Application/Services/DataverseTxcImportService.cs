using System.IO.Compression;
using System.ServiceModel;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using TALXIS.CLI.Core.Abstractions;
using TALXIS.CLI.Core.Contracts.Dataverse;
using TALXIS.CLI.Logging;
using TALXIS.CLI.Platform.Dataverse.Application.Cmt;
using TALXIS.CLI.Platform.Dataverse.Application.Sdk;
using TALXIS.CLI.Platform.Dataverse.Runtime;

namespace TALXIS.CLI.Platform.Dataverse.Application.Services;

internal sealed class DataverseTxcImportService : IDataPackageService
{
    private const string BypassPluginsParameter = "BypassCustomPluginExecution";
    private const string SuppressFlowsParameter = "MSCRM.SuppressCallbackRegistrationExpanderJob";
    private static readonly int[] ThrottlingErrorCodes = [-2147015903, -2147015902, -2147015898];
    private static readonly TimeSpan ThrottlingDelay = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SqlTimeoutDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(3);
    private const int MaxRetries = 3;

    private readonly Microsoft.Extensions.Logging.ILogger _logger =
        TxcLoggerFactory.CreateLogger(nameof(DataverseTxcImportService));

    public async Task<DataPackageImportResult> ImportAsync(
        string? profileName,
        string dataPackagePath,
        int connectionCount,
        bool batchMode,
        int batchSize,
        bool overrideSafetyChecks,
        int prefetchLimit,
        bool verbose,
        bool bypassPlugins,
        bool suppressFlows,
        CancellationToken ct)
    {
        try
        {
            await DataverseCommandBridge.PrimeTokenAsync(profileName, ct).ConfigureAwait(false);
        }
        catch (MsalUiRequiredException)
        {
            return new DataPackageImportResult(false, null, InteractiveAuthRequired: true);
        }
        catch (Exception ex) when (ex is ConfigurationResolutionException or InvalidOperationException or NotSupportedException)
        {
            return new DataPackageImportResult(false, ex.Message, InteractiveAuthRequired: false);
        }

        if (connectionCount != 1 || batchMode || overrideSafetyChecks || prefetchLimit != 4000)
        {
            _logger.LogDebug(
                "Import options --connection-count, --batch-mode, --override-safety-checks and --prefetch-limit are ignored by --import-engine txc.");
        }

        var safeBatchSize = batchSize > 0 ? batchSize : 600;
        var failures = new List<string>();

        string? workingFolder = null;
        var ownsWorkingFolder = false;

        try
        {
            var (folder, ownsFolder) = PrepareWorkingFolder(dataPackagePath);
            workingFolder = folder;
            ownsWorkingFolder = ownsFolder;

            EnsureRequiredFile(workingFolder, "data_schema.xml");
            EnsureRequiredFile(workingFolder, "data.xml");
            EnsureRequiredFile(workingFolder, "data_keys.xml");

            var keyDictionary = KeyDictionary.Load(workingFolder);
            var parsedEntities = CmtDataXmlParser.Parse(workingFolder);

            using var conn = await DataverseCommandBridge.ConnectAsync(profileName, ct).ConfigureAwait(false);

            var keyFieldMap = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entityRecords in parsedEntities)
            {
                var keyFields = keyDictionary.GetKeyFieldsForEntity(entityRecords.EntityLogicalName);
                if (keyFields.Count == 0)
                {
                    return new DataPackageImportResult(
                        false,
                        $"Entity '{entityRecords.EntityLogicalName}' in data.xml has no key declaration in data_keys.xml.",
                        InteractiveAuthRequired: false);
                }

                var isRegistered = await ValidateAlternateKeyRegistrationAsync(
                    conn,
                    entityRecords.EntityLogicalName,
                    keyFields,
                    ct).ConfigureAwait(false);

                if (!isRegistered)
                {
                    var keyList = string.Join(", ", keyFields);
                    return new DataPackageImportResult(
                        false,
                        $"Entity '{entityRecords.EntityLogicalName}' key declaration [{keyList}] is not registered as a Dataverse alternate key.",
                        InteractiveAuthRequired: false);
                }

                keyFieldMap[entityRecords.EntityLogicalName] = keyFields;
            }

            foreach (var entityRecords in parsedEntities)
            {
                var keyFields = keyFieldMap[entityRecords.EntityLogicalName];
                foreach (var batch in entityRecords.Records.Chunk(safeBatchSize))
                {
                    ct.ThrowIfCancellationRequested();

                    var targets = new EntityCollection { EntityName = entityRecords.EntityLogicalName };
                    foreach (var sourceRecord in batch)
                    {
                        var keyAttributes = new KeyAttributeCollection();
                        foreach (var keyField in keyFields)
                        {
                            if (!sourceRecord.Attributes.TryGetValue(keyField, out var keyValue) || keyValue is null)
                                throw new InvalidOperationException($"Entity '{entityRecords.EntityLogicalName}' record is missing key field '{keyField}'.");
                            keyAttributes[keyField] = keyValue;
                        }

                        var target = new Entity(entityRecords.EntityLogicalName, keyAttributes);
                        foreach (var attribute in sourceRecord.Attributes)
                        {
                            if (keyFields.Contains(attribute.Key, StringComparer.OrdinalIgnoreCase))
                                continue;
                            target.Attributes[attribute.Key] = attribute.Value;
                        }
                        targets.Entities.Add(target);
                    }

                    var request = new UpsertMultipleRequest { Targets = targets };
                    if (bypassPlugins)
                        request.Parameters[BypassPluginsParameter] = true;
                    if (suppressFlows)
                        request.Parameters[SuppressFlowsParameter] = true;

                    try
                    {
                        await ExecuteWithRetryAsync(conn, request, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        var message = $"Entity '{entityRecords.EntityLogicalName}' batch failed: {ex.Message}";
                        _logger.LogError(ex, "TXC import batch failed for entity {Entity}", entityRecords.EntityLogicalName);
                        failures.Add(message);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return new DataPackageImportResult(false, ex.Message, InteractiveAuthRequired: false);
        }
        finally
        {
            if (ownsWorkingFolder && workingFolder is not null)
            {
                try { Directory.Delete(workingFolder, recursive: true); }
                catch (Exception ex) { _logger.LogDebug(ex, "Best-effort cleanup of TXC import working folder failed."); }
            }
        }

        if (failures.Count > 0)
            return new DataPackageImportResult(false, string.Join(Environment.NewLine, failures), InteractiveAuthRequired: false);

        if (verbose)
            _logger.LogInformation("TXC data import completed successfully.");
        return new DataPackageImportResult(true, null, InteractiveAuthRequired: false);
    }

    public Task<DataPackageExportResult> ExportAsync(
        string? profileName,
        string schemaPath,
        string outputPath,
        bool exportFiles,
        bool verbose,
        CancellationToken ct)
    {
        _ = profileName;
        _ = schemaPath;
        _ = outputPath;
        _ = exportFiles;
        _ = verbose;
        _ = ct;

        throw new NotSupportedException(
            "The txc import engine does not support data package export. Use the CMT engine instead.");
    }

    private static (string WorkingFolder, bool OwnsFolder) PrepareWorkingFolder(string dataPackagePath)
    {
        var fullPath = Path.GetFullPath(dataPackagePath);
        if (Directory.Exists(fullPath))
            return (fullPath, false);

        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Data package not found: '{fullPath}'", fullPath);

        var workingFolder = Path.Combine(
            Path.GetTempPath(),
            "txc",
            "data-pkg-import",
            $"{Path.GetFileNameWithoutExtension(fullPath)}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingFolder);
        ZipFile.ExtractToDirectory(fullPath, workingFolder, overwriteFiles: true);
        return (workingFolder, true);
    }

    private static void EnsureRequiredFile(string workingFolder, string fileName)
    {
        var path = Path.Combine(workingFolder, fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Required file '{fileName}' was not found in package folder '{workingFolder}'.", path);
    }

    private static async Task<bool> ValidateAlternateKeyRegistrationAsync(
        DataverseConnection conn,
        string entityLogicalName,
        IReadOnlyList<string> keyFields,
        CancellationToken ct)
    {
        var response = (RetrieveEntityResponse)await conn.Client.ExecuteAsync(
            new RetrieveEntityRequest
            {
                LogicalName = entityLogicalName,
                EntityFilters = EntityFilters.Entity,
                RetrieveAsIfPublished = true
            }, ct).ConfigureAwait(false);

        var expected = new HashSet<string>(keyFields, StringComparer.OrdinalIgnoreCase);
        foreach (var metadata in response.EntityMetadata?.Keys ?? Array.Empty<EntityKeyMetadata>())
        {
            var keyAttributes = metadata.KeyAttributes ?? Array.Empty<string>();
            if (keyAttributes.Length == expected.Count &&
                keyAttributes.All(expected.Contains))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task ExecuteWithRetryAsync(
        DataverseConnection conn,
        OrganizationRequest request,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await conn.Client.ExecuteAsync(request, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                if (attempt >= MaxRetries || !TryGetRetryDelay(ex, attempt, out var delay))
                    throw;
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool TryGetRetryDelay(Exception ex, int attempt, out TimeSpan delay)
    {
        delay = TimeSpan.FromSeconds(DefaultRetryDelay.TotalSeconds * Math.Pow(2, attempt));

        if (ex is HttpRequestException httpEx)
        {
            if (httpEx.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                delay = ThrottlingDelay;
                return true;
            }

            if (httpEx.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
            {
                delay = ThrottlingDelay;
                return true;
            }
        }

        var fault = FindFault(ex);
        if (fault is null)
            return false;

        var errorCode = fault.Detail.ErrorCode;
        if (ThrottlingErrorCodes.Contains(errorCode))
        {
            delay = TryGetRetryAfterDelay(fault.Detail.ErrorDetails, out var retryAfter)
                ? retryAfter
                : ThrottlingDelay;
            return true;
        }

        if (errorCode == -2147204784 && fault.Detail.InnerFault?.ErrorCode == -2146232060)
        {
            delay = SqlTimeoutDelay;
            return true;
        }

        return false;
    }

    private static bool TryGetRetryAfterDelay(
        DataCollection<string, object> errorDetails,
        out TimeSpan delay)
    {
        delay = default;
        if (!errorDetails.TryGetValue("Retry-After", out var value) || value is null)
            return false;

        if (value is int seconds)
        {
            delay = TimeSpan.FromSeconds(seconds);
            return true;
        }

        if (value is string text && int.TryParse(text, out var parsedSeconds))
        {
            delay = TimeSpan.FromSeconds(parsedSeconds);
            return true;
        }

        return false;
    }

    private static FaultException<OrganizationServiceFault>? FindFault(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is FaultException<OrganizationServiceFault> fault)
                return fault;
        }

        return null;
    }
}
