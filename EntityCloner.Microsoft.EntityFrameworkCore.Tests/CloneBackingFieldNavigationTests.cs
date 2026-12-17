using System.Linq;
using System.Threading.Tasks;
using EntityCloner.Microsoft.EntityFrameworkCore.Tests.TestBase;
using EntityCloner.Microsoft.EntityFrameworkCore.Tests.TestModels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EntityCloner.Microsoft.EntityFrameworkCore.Tests
{
    public class CloneBackingFieldNavigationTests : DbContextTestBase
    {
        private readonly Library _library;

        public CloneBackingFieldNavigationTests() : base(nameof(CloneBackingFieldNavigationTests))
        {
            _library = new Library { Name = "Library1" };
            _library.AddBook(new Book { Title = "Book1" });
            _library.AddBook(new Book { Title = "Book2" });
            _library.AddMagazine(new Magazine { Title = "Magazine1" });

            TestDbContext.Set<Library>().Add(_library);
            TestDbContext.SaveChanges();
        }

        [Theory]
        [InlineData(SerializationMethods.NewtonsoftJson)]
        [InlineData(SerializationMethods.SystemTextJson)]
        public async Task Library_ReadOnlyCollectionNavigationWithBackingField_ShouldBeCloned(SerializationMethods serializationMethod)
        {
            // Arrange
            var entity = await TestDbContext.Set<Library>()
                .Include(l => l.Books)
                .Where(l => l.Id == _library.Id)
                .AsNoTracking()
                .SingleAsync();

            // Act
            var clone = await TestDbContext.CloneAsync(entity, new CloneOptions { SerializationMethod = serializationMethod });

            // Assert
            Assert.NotNull(clone);
            Assert.Equal(0, clone.Id);
            Assert.Equal(_library.Name, clone.Name);
            Assert.Equal(2, clone.Books.Count);
            Assert.All(clone.Books, book =>
            {
                Assert.Equal(0, book.Id);
                Assert.Equal(0, book.LibraryId);
                Assert.Same(clone, book.Library);
            });
            Assert.Equal(new[] { "Book1", "Book2" }, clone.Books.Select(b => b.Title).OrderBy(t => t));
            Assert.All(clone.Books, book => Assert.DoesNotContain(book, entity.Books));
        }

        [Theory]
        [InlineData(SerializationMethods.NewtonsoftJson)]
        [InlineData(SerializationMethods.SystemTextJson)]
        public async Task Library_FieldOnlyCollectionNavigation_ShouldBeCloned(SerializationMethods serializationMethod)
        {
            // Arrange
            var entity = await TestDbContext.Set<Library>()
                .Include("_magazines")
                .Where(l => l.Id == _library.Id)
                .AsNoTracking()
                .SingleAsync();

            // Act
            var clone = await TestDbContext.CloneAsync(entity, new CloneOptions { SerializationMethod = serializationMethod });

            // Assert
            Assert.NotNull(clone);
            var magazine = Assert.Single(clone.GetMagazines());
            Assert.Equal("Magazine1", magazine.Title);
            Assert.Equal(0, magazine.Id);
            Assert.Equal(0, magazine.LibraryId);
            Assert.DoesNotContain(magazine, entity.GetMagazines());
        }

        [Theory]
        [InlineData(SerializationMethods.NewtonsoftJson)]
        [InlineData(SerializationMethods.SystemTextJson)]
        public async Task Library_WithoutIncludes_ShouldHaveEmptyNavigations(SerializationMethods serializationMethod)
        {
            // Arrange
            var entity = await TestDbContext.Set<Library>()
                .Where(l => l.Id == _library.Id)
                .AsNoTracking()
                .SingleAsync();

            // Act
            var clone = await TestDbContext.CloneAsync(entity, new CloneOptions { SerializationMethod = serializationMethod });

            // Assert
            Assert.NotNull(clone);
            Assert.Empty(clone.Books);
            Assert.Empty(clone.GetMagazines());
        }
    }
}
