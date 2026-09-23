using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace SIL.Harmony.Db.EntityConfig;

public class EntityTouchEntityConfig : IEntityTypeConfiguration<EntityTouch>
{
    public void Configure(EntityTypeBuilder<EntityTouch> builder)
    {
        builder.ToTable("EntityTouches");
        builder.HasKey(t => new { t.EntityId, t.CommitId, t.ChangeIndex });
        builder
            .HasOne(t => t.Commit)
            .WithMany()
            .HasForeignKey(t => t.CommitId);
    }
}
