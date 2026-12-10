using Microsoft.EntityFrameworkCore;

namespace NLightning.Infrastructure.Persistence.EntityConfiguration.Crypto;

using Entities.Crypto;
using Enums;

public static class ShrincsCounterEntityConfiguration
{
    /// <summary>A SHRINCS public key (Domain <c>ShrincsConstants.PubKeyLen</c>).</summary>
    public const int PublicKeyLength = 48;

    /// <summary>The digest a claim is recorded under.</summary>
    public const int MessageDigestLength = 32;

    /// <summary>The longest stored reason of a stateless-only mark.</summary>
    public const int ReasonMaxLength = 128;

    public static void ConfigureShrincsCounterEntities(this ModelBuilder modelBuilder, DatabaseType databaseType)
    {
        modelBuilder.Entity<ShrincsCounterEntity>(entity =>
        {
            // One row per registered SHRINCS key (migration AddShrincsCounters, NL-1438)
            entity.HasKey(e => e.PublicKey);
            entity.Property(e => e.PublicKey).IsRequired();
            entity.Property(e => e.NextCounter).IsRequired();
            entity.Property(e => e.StatelessOnly).IsRequired();
            entity.Property(e => e.StatelessOnlyReason).HasMaxLength(ReasonMaxLength).IsRequired(false);

            if (databaseType == DatabaseType.MicrosoftSql)
                entity.Property(e => e.PublicKey).HasColumnType($"varbinary({PublicKeyLength})");
        });

        modelBuilder.Entity<ShrincsCounterClaimEntity>(entity =>
        {
            // One row per counter handed out; never updated or deleted
            entity.HasKey(e => new { e.PublicKey, e.Counter });
            entity.Property(e => e.PublicKey).IsRequired();
            entity.Property(e => e.Counter).IsRequired().ValueGeneratedNever();
            entity.Property(e => e.MessageDigest).IsRequired();
            entity.HasIndex(e => new { e.PublicKey, e.MessageDigest }).IsUnique();
            entity.HasOne<ShrincsCounterEntity>()
                  .WithMany()
                  .HasForeignKey(e => e.PublicKey)
                  .OnDelete(DeleteBehavior.Restrict);

            if (databaseType == DatabaseType.MicrosoftSql)
            {
                entity.Property(e => e.PublicKey).HasColumnType($"varbinary({PublicKeyLength})");
                entity.Property(e => e.MessageDigest).HasColumnType($"varbinary({MessageDigestLength})");
            }
        });
    }
}