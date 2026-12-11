using System;
using System.ComponentModel.DataAnnotations;

namespace FreeAgencyAuctionAPI.Models
{
    // One row per Auth0 sub (google-oauth2|…, auth0|…) that belongs to an owner. A person who logs in
    // with Google one year and email/password the next has two subs but one owner.
    public partial class OwnerIdentityEntity
    {
        [Key]
        public int Id { get; set; }
        public int OwnerId { get; set; }
        public string AuthId { get; set; } = null!;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        // Email as reported by Auth0 /userinfo (server-side, not the client). Used ONLY to detect a
        // likely duplicate profile and prompt a user-proved link — never to auto-link, since
        // free-tier Auth0 password emails are unverified. "" = looked up, none available.
        public string? Email { get; set; }
        public string? Provider { get; set; }
        public virtual OwnerEntity Owner { get; set; } = null!;
    }
}
