using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace FinTeczka.Infrastructure.Persistence.EfCore;

/// <summary>Fabryka dla narzędzia dotnet-ef (migracje).</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<FinTeczkaDbContext>
{
    public FinTeczkaDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<FinTeczkaDbContext>().UseSqlite("Data Source=design.db").Options);
}
