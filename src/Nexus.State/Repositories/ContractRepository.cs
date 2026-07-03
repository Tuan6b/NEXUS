using Dapper;
using Microsoft.Data.Sqlite;
using Nexus.Core.Domain;

namespace Nexus.State.Repositories;

public sealed class ContractRepository : IContractReader
{
    private readonly SqliteConnection _conn;

    public ContractRepository(SqliteConnection conn) => _conn = conn;

    public async Task UpsertAsync(Contract contract)
    {
        await _conn.ExecuteAsync("""
            INSERT INTO Contracts (Module, Method, Signature, Status)
            VALUES (@Module, @Method, @Signature, @Status)
            ON CONFLICT(Module, Method) DO UPDATE SET
                Signature = excluded.Signature,
                Status = excluded.Status
            """,
            new { contract.Module, contract.Method, contract.Signature, contract.Status });
    }

    public async Task<IEnumerable<Contract>> GetByModuleAsync(string module)
    {
        var rows = await _conn.QueryAsync<ContractRow>(
            "SELECT * FROM Contracts WHERE Module = @Module", new { Module = module });
        return rows.Select(r => new Contract(r.Module, r.Method, r.Signature, r.Status));
    }

    public async Task<Contract?> GetByModuleAndMethodAsync(string module, string method)
    {
        var row = await _conn.QueryFirstOrDefaultAsync<ContractRow>(
            "SELECT * FROM Contracts WHERE Module = @Module AND Method = @Method",
            new { Module = module, Method = method });
        return row is null ? null : new Contract(row.Module, row.Method, row.Signature, row.Status);
    }

    private sealed class ContractRow
    {
        public string Module { get; set; } = "";
        public string Method { get; set; } = "";
        public string Signature { get; set; } = "";
        public string Status { get; set; } = "";
    }
}
