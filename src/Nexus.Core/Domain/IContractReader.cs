namespace Nexus.Core.Domain;

// Seam so Nexus.Mcp can read published contracts (FR-17/UC-04) without
// depending on Nexus.State/Dapper directly. Implemented by ContractRepository.
public interface IContractReader
{
    Task<IEnumerable<Contract>> GetByModuleAsync(string module);
}
