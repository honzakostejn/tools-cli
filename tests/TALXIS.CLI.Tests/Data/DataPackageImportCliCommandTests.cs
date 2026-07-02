using Microsoft.Extensions.DependencyInjection;
using TALXIS.CLI.Core.Contracts.Dataverse;
using TALXIS.CLI.Core.DependencyInjection;
using TALXIS.CLI.Features.Data;
using Xunit;

namespace TALXIS.CLI.Tests.Data;

[Collection("TxcServicesSerial")]
public sealed class DataPackageImportCliCommandTests : IDisposable
{
    [Fact]
    public async Task RunAsync_UsesCmtEngineByDefault()
    {
        using var temp = new TempDir();
        var cmtService = new FakeDataPackageService();
        var txcService = new FakeDataPackageService();
        InitializeServices(cmtService, txcService);

        var exit = await new DataPackageImportCliCommand
        {
            Data = temp.Path,
            ImportEngine = "cmt"
        }.RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(1, cmtService.ImportCalls);
        Assert.Equal(0, txcService.ImportCalls);
        Assert.False(cmtService.LastBypassPlugins);
        Assert.False(cmtService.LastSuppressFlows);
    }

    [Fact]
    public async Task RunAsync_PassesTxcFlagsToTxcEngine()
    {
        using var temp = new TempDir();
        var cmtService = new FakeDataPackageService();
        var txcService = new FakeDataPackageService();
        InitializeServices(cmtService, txcService);

        var exit = await new DataPackageImportCliCommand
        {
            Data = temp.Path,
            ImportEngine = "txc",
            BypassPlugins = true,
            SuppressFlows = true,
            BatchSize = 250
        }.RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(0, cmtService.ImportCalls);
        Assert.Equal(1, txcService.ImportCalls);
        Assert.True(txcService.LastBypassPlugins);
        Assert.True(txcService.LastSuppressFlows);
        Assert.Equal(250, txcService.LastBatchSize);
    }

    [Fact]
    public async Task RunAsync_ReturnsValidationErrorForUnknownImportEngine()
    {
        using var temp = new TempDir();
        InitializeServices(new FakeDataPackageService(), new FakeDataPackageService());

        var exit = await new DataPackageImportCliCommand
        {
            Data = temp.Path,
            ImportEngine = "unknown"
        }.RunAsync();

        Assert.Equal(2, exit);
    }

    private static void InitializeServices(FakeDataPackageService cmtService, FakeDataPackageService txcService)
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IDataPackageService>("cmt", (_, _) => cmtService);
        services.AddKeyedSingleton<IDataPackageService>("txc", (_, _) => txcService);
        TxcServices.Initialize(services.BuildServiceProvider());
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"txc-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "data.xml"), "<entities/>");
            File.WriteAllText(System.IO.Path.Combine(Path, "data_schema.xml"), "<entities/>");
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }

    public void Dispose()
    {
        TxcServices.Reset();
    }

    private sealed class FakeDataPackageService : IDataPackageService
    {
        public int ImportCalls { get; private set; }
        public bool LastBypassPlugins { get; private set; }
        public bool LastSuppressFlows { get; private set; }
        public int LastBatchSize { get; private set; }

        public Task<DataPackageImportResult> ImportAsync(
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
            _ = profileName;
            _ = dataPackagePath;
            _ = connectionCount;
            _ = batchMode;
            _ = overrideSafetyChecks;
            _ = prefetchLimit;
            _ = verbose;
            _ = ct;

            ImportCalls++;
            LastBypassPlugins = bypassPlugins;
            LastSuppressFlows = suppressFlows;
            LastBatchSize = batchSize;
            return Task.FromResult(new DataPackageImportResult(true, null, InteractiveAuthRequired: false));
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
            throw new NotSupportedException();
        }
    }
}
