using System.Linq;
using System.Threading.Tasks;
using EntityCloner.Microsoft.EntityFrameworkCore.Tests.TestBase;
using EntityCloner.Microsoft.EntityFrameworkCore.Tests.TestModels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EntityCloner.Microsoft.EntityFrameworkCore.Tests
{
    /// <summary>
    /// With PreservePrimaryKeyIdentity the same entity can be loaded via include paths with different filters (filtered include).
    /// The collections of these instances contain different items; the clone must contain all of them.
    /// </summary>
    public class PreservePrimaryKeyIdentityFilteredIncludeTests : DbContextTestBase
    {
        private readonly Blog _blog;
        private readonly Tag _tag;

        public PreservePrimaryKeyIdentityFilteredIncludeTests() : base(nameof(PreservePrimaryKeyIdentityFilteredIncludeTests))
        {
            _tag = new Tag { Text = "tag1", TagHeader = new TagHeader { Header = "header" } };
            _tag.TagIpAddresses.Add(new TagIpAddress { IpAddress = "A-1" });
            _tag.TagIpAddresses.Add(new TagIpAddress { IpAddress = "A-2" });
            _tag.TagIpAddresses.Add(new TagIpAddress { IpAddress = "B-1" });
            _tag.TagIpAddresses.Add(new TagIpAddress { IpAddress = "B-2" });
            _tag.TagIpAddresses.Add(new TagIpAddress { IpAddress = "C-1" });

            _blog = new Blog { Name = "blog" };
            var post = new Post { Title = "post", Blog = _blog };
            post.Tags.Add(_tag);
            _blog.Posts.Add(post);
            _blog.FirstTag = _tag;

            TestDbContext.Add(_blog);
            TestDbContext.SaveChanges();
            TestDbContext.ChangeTracker.Clear();
        }

        [Fact]
        public async Task SameEntityViaPathsWithDifferentFilters_ShouldContainItemsOfAllPaths()
        {
            // Act
            var clone = await TestDbContext.CloneAsync<Blog>(
                q => q
                    .Include(b => b.FirstTag).ThenInclude(t => t.TagIpAddresses.Where(i => i.IpAddress.StartsWith("A")))
                    .Include(b => b.Posts).ThenInclude(p => p.Tags).ThenInclude(t => t.TagIpAddresses.Where(i => i.IpAddress.StartsWith("B"))),
                new CloneOptions { PreservePrimaryKeyIdentity = true },
                _blog.Id);

            // Assert
            var cloneFirstTag = clone.FirstTag;
            var clonePostTag = clone.Posts.Single().Tags.Single();
            Assert.Same(cloneFirstTag, clonePostTag);

            Assert.Equal(new[] { "A-1", "A-2", "B-1", "B-2" }, cloneFirstTag.TagIpAddresses.Select(i => i.IpAddress).OrderBy(x => x));
            Assert.All(cloneFirstTag.TagIpAddresses, i =>
            {
                Assert.Equal(0, i.Id);
                Assert.Equal(0, i.TagId);
                Assert.Same(cloneFirstTag, i.Tag);
            });
        }

        [Fact]
        public async Task SameEntityViaPathsWithOverlappingFilters_ShouldNotDuplicateItems()
        {
            // Act
            var clone = await TestDbContext.CloneAsync<Blog>(
                q => q
                    .Include(b => b.FirstTag).ThenInclude(t => t.TagIpAddresses.Where(i => i.IpAddress.StartsWith("A") || i.IpAddress == "B-1"))
                    .Include(b => b.Posts).ThenInclude(p => p.Tags).ThenInclude(t => t.TagIpAddresses.Where(i => i.IpAddress.StartsWith("B") || i.IpAddress == "A-1")),
                new CloneOptions { PreservePrimaryKeyIdentity = true },
                _blog.Id);

            // Assert
            Assert.Equal(new[] { "A-1", "A-2", "B-1", "B-2" }, clone.FirstTag.TagIpAddresses.Select(i => i.IpAddress).OrderBy(x => x));
            Assert.Equal(4, clone.FirstTag.TagIpAddresses.Distinct().Count());
        }

        [Fact]
        public async Task SameEntityViaPathsWithDifferentFilters_SavedClone_ShouldContainItemsOfAllPaths()
        {
            // Arrange
            var clone = await TestDbContext.CloneAsync<Blog>(
                q => q
                    .Include(b => b.FirstTag).ThenInclude(t => t.TagIpAddresses.Where(i => i.IpAddress.StartsWith("A")))
                    .Include(b => b.Posts).ThenInclude(p => p.Tags).ThenInclude(t => t.TagIpAddresses.Where(i => i.IpAddress.StartsWith("B"))),
                new CloneOptions { PreservePrimaryKeyIdentity = true },
                _blog.Id);

            // Act
            TestDbContext.Add(clone);
            await TestDbContext.SaveChangesAsync();
            TestDbContext.ChangeTracker.Clear();

            // Assert
            Assert.NotEqual(_blog.Id, clone.Id);
            Assert.NotEqual(_tag.Id, clone.FirstTag.Id);
            Assert.Equal(2, await TestDbContext.Set<Tag>().CountAsync()); // original + 1 clone, not 2 clones

            var savedIpAddresses = await TestDbContext.Set<TagIpAddress>()
                .Where(i => i.TagId == clone.FirstTag.Id)
                .Select(i => i.IpAddress)
                .ToListAsync();
            Assert.Equal(new[] { "A-1", "A-2", "B-1", "B-2" }, savedIpAddresses.OrderBy(x => x));
        }
    }
}
