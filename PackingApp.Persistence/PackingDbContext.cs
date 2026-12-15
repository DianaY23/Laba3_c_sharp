
using Microsoft.EntityFrameworkCore;
using PackingApp.Core;

namespace PackingApp.Persistence;
public sealed class SavedRun
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public DateTime SavedAtUtc { get; set; }
    public int Generation { get; set; }

    public int PopulationSize { get; set; }
    public int GenerationsPerStep { get; set; }
    public double MutationRate { get; set; }
    public int MigrationCount { get; set; }
    public int Seed { get; set; }

    public List<SavedSquare> Problem { get; set; } = new();
    public List<SavedIndividual> Individuals { get; set; } = new();
}

public sealed class SavedSquare
{
    public int Id { get; set; }
    public int SavedRunId { get; set; }
    public int SquareId { get; set; }
    public int Side { get; set; }

    public SavedRun? Run { get; set; }
}

public sealed class SavedIndividual
{
    public int Id { get; set; }
    public int SavedRunId { get; set; }
    public int Index { get; set; }
    public bool IsBest { get; set; }

    public SavedRun? Run { get; set; }
    public List<SavedPlacement> Placements { get; set; } = new();
}

// Размещение квадрата.
public sealed class SavedPlacement
{
    public int Id { get; set; }
    public int SavedIndividualId { get; set; }
    public int SquareId { get; set; }
    public int Side { get; set; }
    public int X { get; set; }
    public int Y { get; set; }

    public SavedIndividual? Individual { get; set; }
}

public sealed class PackingDbContext(
    DbContextOptions<PackingDbContext> options
) : DbContext(options)
{
    public DbSet<SavedRun> SavedRuns => Set<SavedRun>();
    public DbSet<SavedSquare> ProblemSquares => Set<SavedSquare>();
    public DbSet<SavedIndividual> Individuals => Set<SavedIndividual>();
    public DbSet<SavedPlacement> Placements => Set<SavedPlacement>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<SavedRun>()
            .HasIndex(x => x.Name)
            .IsUnique();

        b.Entity<SavedRun>()
            .Property(x => x.Name)
            .HasMaxLength(120)
            .IsRequired();

        b.Entity<SavedRun>()
            .HasMany(x => x.Problem)
            .WithOne(x => x.Run)
            .HasForeignKey(x => x.SavedRunId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<SavedRun>()
            .HasMany(x => x.Individuals)
            .WithOne(x => x.Run)
            .HasForeignKey(x => x.SavedRunId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<SavedIndividual>()
            .HasMany(x => x.Placements)
            .WithOne(x => x.Individual)
            .HasForeignKey(x => x.SavedIndividualId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<SavedSquare>()
            .HasIndex(x => new { x.SavedRunId, x.SquareId })
            .IsUnique();

        b.Entity<SavedIndividual>()
            .HasIndex(x => new { x.SavedRunId, x.Index });

        b.Entity<SavedPlacement>()
            .HasIndex(x => new { x.SavedIndividualId, x.SquareId })
            .IsUnique();
    }
}

public sealed class RunStore(PackingDbContext db)
{
    public async Task SaveAsync(
        string name,
        IslandState state,
        PackingIndividual best,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Укажите имя сохранения.");

        name = name.Trim();

        await using var tx =
            await db.Database.BeginTransactionAsync(ct);

        var row = await db.SavedRuns
            .Include(x => x.Problem)
            .Include(x => x.Individuals)
                .ThenInclude(x => x.Placements)
            .SingleOrDefaultAsync(x => x.Name == name, ct);

        if (row is null)
        {
            row = new SavedRun { Name = name };
            db.SavedRuns.Add(row);
        }
        else
        {
            db.ProblemSquares.RemoveRange(row.Problem);
            db.Individuals.RemoveRange(row.Individuals);

            await db.SaveChangesAsync(ct);

            row.Problem = new List<SavedSquare>();
            row.Individuals = new List<SavedIndividual>();
        }

        row.SavedAtUtc = DateTime.UtcNow;
        row.Generation = state.Generation;

        row.PopulationSize = state.Options.PopulationSize;
        row.GenerationsPerStep = state.Options.GenerationsPerStep;
        row.MutationRate = state.Options.MutationRate;
        row.MigrationCount = state.Options.MigrationCount;
        row.Seed = state.Options.Seed;

        row.Problem = state.Problem
            .Select(s => new SavedSquare
            {
                SquareId = s.Id,
                Side = s.Side
            })
            .ToList();

        row.Individuals = state.Population
            .Select((p, i) => ToEntity(p, i, false))
            .Append(ToEntity(best, -1, true))
            .ToList();

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static SavedIndividual ToEntity(
        PackingIndividual individual,
        int index,
        bool isBest)
    {
        return new SavedIndividual
        {
            Index = index,
            IsBest = isBest,
            Placements = individual.Squares
                .Select(s => new SavedPlacement
                {
                    SquareId = s.Id,
                    Side = s.Side,
                    X = s.X,
                    Y = s.Y
                })
                .ToList()
        };
    }

    public Task<List<string>> ListAsync(
        CancellationToken ct = default)
    {
        return db.SavedRuns
            .OrderByDescending(x => x.SavedAtUtc)
            .Select(x => x.Name)
            .ToListAsync(ct);
    }

    public async Task<(IslandState State, PackingIndividual Best)?> LoadAsync(
        string name,
        CancellationToken ct = default)
    {
        var row = await db.SavedRuns
            .AsNoTracking()
            .Include(x => x.Problem)
            .Include(x => x.Individuals)
                .ThenInclude(x => x.Placements)
            .SingleOrDefaultAsync(x => x.Name == name, ct);

        if (row is null)
            return null;

        PackingIndividual Convert(SavedIndividual saved)
        {
            var placements = saved.Placements
                .Select(p => new PlacedSquare(
                    p.SquareId,
                    p.Side,
                    p.X,
                    p.Y))
                .ToList();

            var individual = new PackingIndividual
            {
                Squares = placements
            };

            PackingMetrics.Recalculate(individual);
            return individual;
        }

        var population = row.Individuals
            .Where(x => !x.IsBest)
            .OrderBy(x => x.Index)
            .Select(Convert)
            .ToList();

        var bestEntity = row.Individuals
            .SingleOrDefault(x => x.IsBest);

        if (bestEntity is null)
        {
            throw new InvalidOperationException(
                "В сохранении отсутствует лучшая особь.");
        }

        var options = new GaOptions(
            row.PopulationSize,
            row.GenerationsPerStep,
            row.MutationRate,
            row.MigrationCount,
            row.Seed);

        var problem = row.Problem
            .Select(s => new Square(s.SquareId, s.Side))
            .OrderBy(s => s.Id)
            .ToList();

        var state = new IslandState(
            problem,
            population,
            row.Generation,
            options);

        return (state, Convert(bestEntity));
    }
}
