using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using EntityCloner.Microsoft.EntityFrameworkCore.Tests.TestBase;
using EntityCloner.Microsoft.EntityFrameworkCore.Tests.TestModels;
using Xunit;

namespace EntityCloner.Microsoft.EntityFrameworkCore.Tests
{
    /// <summary>
    /// Regression tests for graphs with inverse navigations (child.Parent) on many entities.
    /// Each entity used to be serialized together with the complete reachable graph, which made cloning O(n^2).
    /// </summary>
    public class LargeGraphPerformanceTests : DbContextTestBase
    {
        private const int NumberOfOrderLines = 2000;
        private readonly Order _order;

        public LargeGraphPerformanceTests() : base(nameof(LargeGraphPerformanceTests))
        {
            var country = new Country { Name = "Netherlands" };
            var customer = new Customer
            {
                RowVersion = new[] { byte.MinValue },
                Address = new Address { HouseNumber = 1, Street = "Street", Country = country }
            };
            _order = new Order
            {
                RowVersion = new[] { byte.MinValue },
                Customer = customer,
                Description = "Large order",
                InstallationAddress = new Address { HouseNumber = 1, Street = "Street", Country = country },
                TotalOrderPrice = new Money { Amount = 1m, Currency = "EUR" },
            };
            var article = new Article { RowVersion = new[] { byte.MinValue } };
            for (int i = 0; i < NumberOfOrderLines; i++)
            {
                _order.OrderLines.Add(new OrderLine
                {
                    RowVersion = new[] { byte.MinValue },
                    Quantity = i,
                    Article = article,
                    UnitPrice = new Money { Amount = i, Currency = "EUR" }
                });
            }

            TestDbContext.Add(_order);
            TestDbContext.SaveChanges();
            TestDbContext.ChangeTracker.Clear();
        }

        [Theory]
        [InlineData(SerializationMethods.NewtonsoftJson)]
        [InlineData(SerializationMethods.SystemTextJson)]
        public async Task CloneById_GraphWithInverseNavigations_ShouldScaleLinearly(SerializationMethods serializationMethod)
        {
            var stopwatch = Stopwatch.StartNew();

            var clone = await TestDbContext.CloneAsync<Order>(
                q => q.Include(o => o.OrderLines).ThenInclude(ol => ol.Article),
                new CloneOptions { SerializationMethod = serializationMethod },
                _order.Id);

            stopwatch.Stop();

            Assert.Equal(NumberOfOrderLines, clone.OrderLines.Count);
            Assert.All(clone.OrderLines, ol =>
            {
                Assert.Equal(0, ol.Id);
                Assert.Equal(0, ol.OrderId);
                Assert.Same(clone, ol.Order);
                Assert.NotNull(ol.Article);
                Assert.NotNull(ol.UnitPrice);
            });
            Assert.Equal(0, clone.Id);
            Assert.Equal(Enumerable.Range(0, NumberOfOrderLines).Sum(i => (decimal)i), clone.OrderLines.Sum(ol => ol.Quantity));

            // The old implementation needed minutes for this graph; linear cloning needs well under a second.
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"Cloning took {stopwatch.Elapsed}");
        }

        [Fact]
        public async Task CloneById_ShouldUsePassedCloneOptions()
        {
            // Article is loaded once per OrderLine (AsNoTracking => separate instances).
            // With PreservePrimaryKeyIdentity the clones must be the same instance; this only works if the options are honored.
            var clone = await TestDbContext.CloneAsync<Order>(
                q => q.Include(o => o.OrderLines).ThenInclude(ol => ol.Article),
                new CloneOptions { PreservePrimaryKeyIdentity = true },
                _order.Id);

            var distinctArticles = clone.OrderLines.Select(ol => ol.Article).Distinct().Count();
            Assert.Equal(1, distinctArticles);
        }
    }
}
