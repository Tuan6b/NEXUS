using Microsoft.Data.Sqlite;
using Nexus.Core.Domain;
using Nexus.State;
using Nexus.State.Repositories;

namespace Nexus.Core.Tests.State;

public sealed class ContractRepositoryTests : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly ContractRepository _repo;

    public ContractRepositoryTests()
    {
        _db = new SqliteConnection("Data Source=:memory:");
        _db.Open();
        DatabaseInitializer.EnsureSchema(_db);
        _repo = new ContractRepository(_db);
    }

    [Fact]
    public async Task Upsert_ThenGetByModule_ReturnsContract()
    {
        var contract = new Contract("auth", "interface", "IAuthService.java", "Stub");
        await _repo.UpsertAsync(contract);

        var results = (await _repo.GetByModuleAsync("auth")).ToList();

        Assert.Single(results);
        Assert.Equal("auth", results[0].Module);
        Assert.Equal("interface", results[0].Method);
        Assert.Equal("IAuthService.java", results[0].Signature);
    }

    [Fact]
    public async Task Upsert_SameModuleMethod_UpdatesSignature()
    {
        await _repo.UpsertAsync(new Contract("auth", "interface", "OldPath.java", "Stub"));
        await _repo.UpsertAsync(new Contract("auth", "interface", "NewPath.java", "InProgress"));

        var result = await _repo.GetByModuleAndMethodAsync("auth", "interface");

        Assert.NotNull(result);
        Assert.Equal("NewPath.java", result!.Signature);
        Assert.Equal("InProgress", result.Status);
    }

    [Fact]
    public async Task GetByModule_NoMatch_ReturnsEmpty()
    {
        var results = await _repo.GetByModuleAsync("nonexistent");

        Assert.Empty(results);
    }

    [Fact]
    public async Task GetByModuleAndMethod_NoMatch_ReturnsNull()
    {
        var result = await _repo.GetByModuleAndMethodAsync("auth", "interface");

        Assert.Null(result);
    }

    [Fact]
    public async Task MultipleContracts_SameModule_AllReturned()
    {
        await _repo.UpsertAsync(new Contract("auth", "interface", "IAuthService.java", "Stub"));
        await _repo.UpsertAsync(new Contract("auth", "test", "AuthServiceTest.java", "Stub"));

        var results = (await _repo.GetByModuleAsync("auth")).ToList();

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public async Task GetByModule_FiltersOtherModules()
    {
        await _repo.UpsertAsync(new Contract("auth", "interface", "IAuthService.java", "Stub"));
        await _repo.UpsertAsync(new Contract("booking", "interface", "IBookingService.java", "Stub"));

        var results = (await _repo.GetByModuleAsync("auth")).ToList();

        Assert.Single(results);
        Assert.Equal("auth", results[0].Module);
    }

    public void Dispose() => _db.Dispose();
}
