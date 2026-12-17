using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EntityCloner.Microsoft.EntityFrameworkCore.Tests.TestBase;
using EntityCloner.Microsoft.EntityFrameworkCore.Tests.TestModels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EntityCloner.Microsoft.EntityFrameworkCore.Tests
{
    public class CloneNullNavigationTests : DbContextTestBase
    {
        private readonly Blog _blog;

        public CloneNullNavigationTests() : base(nameof(CloneNullNavigationTests))
        {
            _blog = new Blog
            {
                Name = "Blog1"
            };

            TestDbContext.Set<Blog>().Add(_blog);
            TestDbContext.SaveChanges();
        }

        [Theory]
        [InlineData(SerializationMethods.NewtonsoftJson)]
        [InlineData(SerializationMethods.SystemTextJson)]
        public async Task Blog_CollectionNavigationNullInSource_ShouldBeNullInClone(SerializationMethods serializationMethod)
        {
            // Arrange
            var entity = await TestDbContext.Set<Blog>()
                .Where(b => b.Id == _blog.Id)
                .AsNoTracking()
                .SingleAsync();
            entity.Posts = null;

            // Act
            var clone = await TestDbContext.CloneAsync(entity, new CloneOptions { SerializationMethod = serializationMethod });

            // Assert
            Assert.NotNull(clone);
            Assert.Equal(_blog.Name, clone.Name);
            Assert.Null(clone.Posts);
            Assert.Null(clone.Assets);
        }

        [Theory]
        [InlineData(SerializationMethods.NewtonsoftJson)]
        [InlineData(SerializationMethods.SystemTextJson)]
        public async Task Blog_CollectionNavigationEmptyInSource_ShouldBeEmptyInClone(SerializationMethods serializationMethod)
        {
            // Arrange
            var entity = await TestDbContext.Set<Blog>()
                .Where(b => b.Id == _blog.Id)
                .AsNoTracking()
                .SingleAsync();

            // Act
            var clone = await TestDbContext.CloneAsync(entity, new CloneOptions { SerializationMethod = serializationMethod });

            // Assert
            Assert.NotNull(clone);
            Assert.NotNull(clone.Posts);
            Assert.Empty(clone.Posts);
            Assert.NotSame(entity.Posts, clone.Posts);
        }

        [Theory]
        [InlineData(SerializationMethods.NewtonsoftJson)]
        [InlineData(SerializationMethods.SystemTextJson)]
        public async Task Blog_UnmappedEntityReferences_ShouldBeEmptyInClone_UnmappedScalarsShouldBeCopied(SerializationMethods serializationMethod)
        {
            // Arrange
            var entity = await TestDbContext.Set<Blog>()
                .Where(b => b.Id == _blog.Id)
                .AsNoTracking()
                .SingleAsync();
            var post = new Post { Title = "Post1" };
            entity.FeaturedPost = post;
            entity.PinnedPosts = new List<Post> { post };
            entity.DisplayName = "Display";

            // Act
            var clone = await TestDbContext.CloneAsync(entity, new CloneOptions { SerializationMethod = serializationMethod });

            // Assert
            Assert.NotNull(clone);
            Assert.Null(clone.FeaturedPost);
            Assert.Null(clone.PinnedPosts);
            Assert.Equal("Display", clone.DisplayName);
        }
    }
}
