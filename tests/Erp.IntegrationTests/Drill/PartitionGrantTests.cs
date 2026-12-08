using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Drill;

/// <summary>
/// R-594 (NFR-17; sibling of R-538), found by the load restore drill: pg_dump locks every partition itself, so the backup login must be able to read
/// each one. A partition made later by <c>meta.ensure_partitions</c> (the monthly partition job) has the same rights as its parent table.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PartitionGrantTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task S153b_R_594_a_partition_made_by_the_monthly_job_can_be_read_by_the_backup_login_like_its_parent()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "pgr");
        var created = await h.ScalarAsync<long>("select count(*) from meta.ensure_partitions(date '2033-01-01', 2) where outcome = 'created'", Ct);
        Assert.True(created > 0, "the job made no partition");

        var without = await h.ScalarAsync<string>("""
            select coalesce(string_agg(n.nspname || '.' || c.relname, ', ' order by n.nspname, c.relname), '')
            from pg_inherits i join pg_class c on c.oid = i.inhrelid join pg_namespace n on n.oid = c.relnamespace
            where c.relkind = 'r' and n.nspname not in ('pg_catalog', 'information_schema') and not has_table_privilege('backup', c.oid, 'select')
            """, Ct);
        Assert.True(without.Length == 0, $"partitions the backup login cannot read: {without}");

        // The same rights as the parent for every login that has any on it (the application logins reach a partition through its parent).
        var differing = await h.ScalarAsync<string>("""
            select coalesce(string_agg(n.nspname || '.' || c.relname || ' ' || r.rolname, ', '), '')
            from pg_inherits i join pg_class c on c.oid = i.inhrelid join pg_class p on p.oid = i.inhparent join pg_namespace n on n.oid = c.relnamespace
            cross join (select rolname from pg_roles where rolname in ('app_rw', 'app_ro', 'app_audit', 'backup')) r
            where c.relkind = 'r' and c.relname ~ '_p2033_0[12]$' and has_table_privilege(r.rolname, p.oid, 'select') and not has_table_privilege(r.rolname, c.oid, 'select')
            """, Ct);
        Assert.True(differing.Length == 0, $"partitions with fewer rights than the parent: {differing}");
    }
}
