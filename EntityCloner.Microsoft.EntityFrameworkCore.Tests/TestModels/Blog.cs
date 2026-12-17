using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;

namespace EntityCloner.Microsoft.EntityFrameworkCore.Tests.TestModels
{
    public class Blog : IEntity
    {
        // https://learn.microsoft.com/en-us/ef/core/change-tracking/relationship-changes

        public int Id { get; set; } // Primary key
        public string Name { get; set; }

        public ICollection<Post> Posts { get; set; } = new List<Post>(); // Collection navigation
        public BlogAssets Assets { get; set; } // Reference navigation
        public int? FirstTagId { get; set; }
        public Tag FirstTag { get; set; }

        [NotMapped]
        public Post FeaturedPost { get; set; } // Unmapped entity reference

        [NotMapped]
        public List<Post> PinnedPosts { get; set; } // Unmapped entity collection

        [NotMapped]
        public string DisplayName { get; set; } // Unmapped scalar
    }
}