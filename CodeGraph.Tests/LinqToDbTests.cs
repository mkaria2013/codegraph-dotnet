using CodeGraph.Extractor;
using Xunit;

namespace CodeGraph.Tests;

public class LinqToDbTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;

        namespace LinqToDB
        {
            public interface ITable<T> : IQueryable<T> where T : class { }

            public static class LinqExtensions
            {
                public static int Insert<T>(this ITable<T> table, T item) where T : class => 0;
                public static int Delete<T>(this IQueryable<T> query) where T : class => 0;
            }

            namespace Data
            {
                public class DataConnection
                {
                    public ITable<T> GetTable<T>() where T : class => null!;
                }
            }
        }

        namespace Shop
        {
            using LinqToDB;
            using LinqToDB.Data;

            public abstract class BaseEntity { public int Id { get; set; } }
            public class Product : BaseEntity { }
            [System.ComponentModel.DataAnnotations.Schema.Table("Orders")]
            public class Order : BaseEntity { }

            public interface IRepository<TEntity> where TEntity : BaseEntity
            {
                IQueryable<TEntity> Table { get; }
                Task<TEntity?> GetByIdAsync(int id);
                Task InsertAsync(TEntity entity);
                Task UpdateAsync(TEntity entity);
                Task DeleteAsync(TEntity entity);
            }

            public class EntityRepository<TEntity> : IRepository<TEntity> where TEntity : BaseEntity
            {
                public IQueryable<TEntity> Table => null!;
                public Task<TEntity?> GetByIdAsync(int id) => null!;
                public Task InsertAsync(TEntity entity) => null!;
                public Task UpdateAsync(TEntity entity) => null!;
                public Task DeleteAsync(TEntity entity) => null!;
            }

            public class ProductService
            {
                private readonly IRepository<Product> _products;
                private readonly IRepository<Order> _orders;
                private readonly DataConnection _db = new();
                public ProductService(IRepository<Product> products, IRepository<Order> orders) { _products = products; _orders = orders; }

                public Task<Product?> Get(int id) => _products.GetByIdAsync(id);
                public int Count() => _products.Table.Count();
                public Task Save(Product product) => _products.InsertAsync(product);
                public async Task Change(Product product) { await _products.UpdateAsync(product); await _orders.DeleteAsync(new Order()); }
                public int Direct() => _db.GetTable<Product>().Count();
                public int Add(Product product) => _db.GetTable<Product>().Insert(product);
                public int Remove() => _db.GetTable<Order>().Where(o => o.Id > 1).Delete();
                public int Plain(List<Product> list) { list.Add(new Product()); return list.Count; }
            }

            public class Concrete
            {
                private readonly EntityRepository<Product> _repository = new();
                public Task One() => _repository.GetByIdAsync(1);
            }

            public class GenericUse<TEntity> where TEntity : BaseEntity
            {
                private readonly IRepository<TEntity> _repository = null!;
                public Task One() => _repository.GetByIdAsync(1);
            }
        }
        """;

    private static (IReadOnlyList<string> Tables, IReadOnlyList<string> Accesses) Analyze() => EfCoreLinker.FindInSource(Source);

    [Fact]
    public void Entity_of_a_repository_becomes_a_table_named_after_the_entity_or_its_table_attribute()
    {
        (IReadOnlyList<string> tables, _) = Analyze();

        Assert.Equal(["table:Orders", "table:Product"], tables);
    }

    [Fact]
    public void Repository_get_and_table_are_reads_and_insert_update_delete_are_writes()
    {
        (_, IReadOnlyList<string> accesses) = Analyze();

        Assert.Contains("ProductService.Get|table:Product|reads", accesses);
        Assert.Contains("ProductService.Count|table:Product|reads", accesses);
        Assert.Contains("ProductService.Save|table:Product|writes", accesses);
        Assert.Contains("ProductService.Change|table:Product|writes", accesses);
        Assert.Contains("ProductService.Change|table:Orders|writes", accesses);
    }

    [Fact]
    public void Linq_to_db_get_table_is_a_read_and_insert_or_delete_on_it_is_a_write()
    {
        (_, IReadOnlyList<string> accesses) = Analyze();

        Assert.Contains("ProductService.Direct|table:Product|reads", accesses);
        Assert.Contains("ProductService.Add|table:Product|writes", accesses);
        Assert.Contains("ProductService.Remove|table:Orders|writes", accesses);
    }

    [Fact]
    public void Concrete_repository_class_counts_but_plain_lists_and_open_generics_do_not()
    {
        (_, IReadOnlyList<string> accesses) = Analyze();

        Assert.Contains("Concrete.One|table:Product|reads", accesses);
        Assert.DoesNotContain(accesses, item => item.StartsWith("ProductService.Plain|", StringComparison.Ordinal));
        Assert.DoesNotContain(accesses, item => item.StartsWith("GenericUse.", StringComparison.Ordinal));
    }
}
