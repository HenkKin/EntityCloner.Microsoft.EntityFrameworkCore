using System.Collections.Generic;

namespace EntityCloner.Microsoft.EntityFrameworkCore.Tests.TestModels
{
    /// <summary>
    /// DDD style entity: navigations without (public) setter, only accessible via backing fields.
    /// </summary>
    public class Library
    {
        private readonly List<Book> _books = new List<Book>();
        private List<Magazine> _magazines = new List<Magazine>();

        public int Id { get; set; }
        public string Name { get; set; }

        // Collection navigation without setter, backed by a readonly field
        public IReadOnlyCollection<Book> Books => _books;

        public void AddBook(Book book) => _books.Add(book);

        // Field-only collection navigation (no property at all)
        public IEnumerable<Magazine> GetMagazines() => _magazines;

        public void AddMagazine(Magazine magazine) => _magazines.Add(magazine);
    }

    public class Book
    {
        public int Id { get; set; }
        public string Title { get; set; }
        public int LibraryId { get; set; }
        public Library Library { get; set; }
    }

    public class Magazine
    {
        public int Id { get; set; }
        public string Title { get; set; }
        public int LibraryId { get; set; }
    }
}
