using CodeGraph.Extractor;
using Xunit;

namespace CodeGraph.Tests;

public class EfCoreLinkerTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.ComponentModel.DataAnnotations.Schema;
        using System.Linq;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;

        namespace Microsoft.EntityFrameworkCore
        {
            public class DbContext
            {
                public DbSet<T> Set<T>() where T : class => new DbSet<T>();
                public int SaveChanges() => 0;
            }

            public class DbSet<T> : IQueryable<T> where T : class
            {
                public T Add(T item) => item;
                public void Remove(T item) { }
                public T? Find(int id) => null;
                public Type ElementType => typeof(T);
                public System.Linq.Expressions.Expression Expression => null!;
                public IQueryProvider Provider => null!;
                public System.Collections.IEnumerator GetEnumerator() => null!;
                IEnumerator<T> IEnumerable<T>.GetEnumerator() => null!;
            }

            namespace Metadata.Builders
            {
                public class EntityTypeBuilder<T> where T : class
                {
                    public EntityTypeBuilder<T> ToTable(string name) => this;
                }
            }

            public interface IEntityTypeConfiguration<T> where T : class
            {
                void Configure(Metadata.Builders.EntityTypeBuilder<T> builder);
            }
        }

        namespace Demo
        {
            [Table("Orders")]
            public class Order { public int Id { get; set; } }

            public class Customer { public int Id { get; set; } }

            public class Unmapped { public int Id { get; set; } }

            public class ShopContext : DbContext
            {
                public DbSet<Order> Orders { get; set; } = null!;
                public DbSet<Customer> Customers { get; set; } = null!;
            }

            public class CustomerConfiguration : IEntityTypeConfiguration<Customer>
            {
                public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Customer> builder)
                {
                    builder.ToTable("Clients");
                }
            }

            public interface IRepository<T> where T : class
            {
                Task AddAsync(T item);
                Task<T?> GetByIdAsync(int id);
                Task<List<T>> ListAsync();
                Task SaveChangesAsync();
                void Validate(T item);
            }

            public class EfRepository<T> : IRepository<T> where T : class
            {
                private readonly ShopContext _context = new();
                public Task AddAsync(T item) { _context.Set<T>().Add(item); return Task.CompletedTask; }
                public Task<T?> GetByIdAsync(int id) { _context.Set<T>().Find(id); return Task.FromResult<T?>(null); }
                public Task<List<T>> ListAsync() => Task.FromResult(new List<T>());
                public Task SaveChangesAsync() => Task.CompletedTask;
                public void Validate(T item) { }
            }

            public class OrderService
            {
                private readonly IRepository<Order> _orders;
                private readonly IRepository<Unmapped> _other;
                public OrderService(IRepository<Order> orders, IRepository<Unmapped> other) { _orders = orders; _other = other; }

                public async Task Create(Order order)
                {
                    await _orders.AddAsync(order);
                    await _orders.SaveChangesAsync();
                }

                public async Task Show(int id)
                {
                    await _orders.GetByIdAsync(id);
                    await _orders.ListAsync();
                }

                public async Task Skip(Unmapped item)
                {
                    await _other.AddAsync(item);
                }

                public void Check(Order order) => _orders.Validate(order);

                public int InMemory(List<Order> list)
                {
                    list.Add(new Order());
                    return list.Count;
                }
            }

            public class DirectService
            {
                private readonly ShopContext _context;
                public DirectService(ShopContext context) { _context = context; }

                public void Write(Customer customer)
                {
                    _context.Customers.Add(customer);
                    _context.SaveChanges();
                }

                public int Read()
                {
                    return _context.Orders.Where(order => order.Id > 1).Count();
                }

                public void Mixed(Order order)
                {
                    _context.Set<Order>().Remove(order);
                    var first = _context.Customers.FirstOrDefault();
                }

                public void SaveOnly() => _context.SaveChanges();
            }
        }
        """;

    private static (IReadOnlyList<string> Tables, IReadOnlyList<string> Accesses) Analyze() =>
        EfCoreLinker.FindInSource(Source);

    [Fact]
    public void Each_dbset_makes_one_table_with_attribute_and_fluent_names()
    {
        (IReadOnlyList<string> tables, _) = Analyze();

        Assert.Equal(["table:Clients", "table:Orders"], tables);
    }

    [Fact]
    public void Repository_calls_map_name_prefixes_to_reads_and_writes()
    {
        (_, IReadOnlyList<string> accesses) = Analyze();

        Assert.Contains("OrderService.Create|table:Orders|writes", accesses);
        Assert.DoesNotContain("OrderService.Create|table:Orders|reads", accesses);
        Assert.Contains("OrderService.Show|table:Orders|reads", accesses);
    }

    [Fact]
    public void Repository_call_with_unknown_prefix_or_unmapped_entity_adds_no_edge()
    {
        (_, IReadOnlyList<string> accesses) = Analyze();

        Assert.DoesNotContain(accesses, item => item.StartsWith("OrderService.Skip|", StringComparison.Ordinal));
        Assert.DoesNotContain(accesses, item => item.StartsWith("OrderService.Check|", StringComparison.Ordinal));
    }

    [Fact]
    public void Plain_list_of_entities_is_not_a_table_access()
    {
        (_, IReadOnlyList<string> accesses) = Analyze();

        Assert.DoesNotContain(accesses, item => item.StartsWith("OrderService.InMemory|", StringComparison.Ordinal));
    }

    [Fact]
    public void Direct_context_use_gives_reads_and_writes_by_method_name()
    {
        (_, IReadOnlyList<string> accesses) = Analyze();

        Assert.Equal(["DirectService.Write|table:Clients|writes"], accesses.Where(item => item.StartsWith("DirectService.Write|", StringComparison.Ordinal)));
        Assert.Equal(["DirectService.Read|table:Orders|reads"], accesses.Where(item => item.StartsWith("DirectService.Read|", StringComparison.Ordinal)));
        Assert.Contains("DirectService.Mixed|table:Orders|writes", accesses);
        Assert.Contains("DirectService.Mixed|table:Clients|reads", accesses);
    }

    [Fact]
    public void SaveChanges_alone_adds_no_edge()
    {
        (_, IReadOnlyList<string> accesses) = Analyze();

        Assert.DoesNotContain(accesses, item => item.StartsWith("DirectService.SaveOnly|", StringComparison.Ordinal));
    }

    [Fact]
    public void Generic_repository_class_with_open_type_argument_adds_no_edge()
    {
        (_, IReadOnlyList<string> accesses) = Analyze();

        Assert.DoesNotContain(accesses, item => item.StartsWith("EfRepository.", StringComparison.Ordinal));
    }
}
