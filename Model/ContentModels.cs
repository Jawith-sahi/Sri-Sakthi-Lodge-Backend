namespace SriSakthiLodge_API.Model
{
    public class SiteContent
    {
        public LocalizedString About { get; set; } = new();
        public AnnouncementContent Announcement { get; set; } = new();
        public List<FaqItem> Faq { get; set; } = new();
        public PoliciesContent Policies { get; set; } = new();
        public FacilitiesContent Facilities { get; set; } = new();
        public List<CmsAmenity> Amenities { get; set; } = new();
        public string? HeroImageUrl { get; set; }
        public string? AboutImageUrl { get; set; }
    }

    public class FacilitiesContent
    {
        public FacilityItem Breakfast { get; set; } = new()
        {
            Active = true,
            Title = new LocalizedString { En = "Complimentary breakfast", Ta = "இலவச காலை உணவு" },
            Description = new LocalizedString
            {
                En = "Breakfast is served 8:00 – 10:00 AM. Please confirm with the lodge when booking.",
                Ta = "காலை உணவு காலை 8:00 – 10:00 மணி வரை. முன்பதிவின் போது லாட்ஜிடம் உறுதி செய்து கொள்ளவும்."
            },
            Icon = "Coffee"
        };

        public FacilityItem Wifi { get; set; } = new()
        {
            Active = true,
            Title = new LocalizedString { En = "Wi-Fi", Ta = "இலவச வை-பை" },
            Description = new LocalizedString { En = "Wi-Fi is available for guests.", Ta = "விருந்தினர்களுக்கு வை-பை வசதி உள்ளது." },
            Icon = "Wifi"
        };

        public FacilityItem Parking { get; set; } = new()
        {
            Active = true,
            Title = new LocalizedString { En = "Car parking opposite the lodge", Ta = "லாட்ஜுக்கு எதிரே கார் பார்க்கிங்" },
            Description = new LocalizedString
            {
                En = "Car parking is available opposite the lodge, about 200 m away (not inside the property).",
                Ta = "லாட்ஜுக்கு எதிரே சுமார் 200 மீட்டர் தொலைவில் கார் பார்க்கிங் வசதி உள்ளது (சொத்தின் உள்ளே இல்லை)."
            },
            Icon = "Car"
        };

        public List<FacilityItem> Custom { get; set; } = new();
    }

    public class FacilityItem
    {
        public bool Active { get; set; } = true;
        public LocalizedString Title { get; set; } = new();
        public LocalizedString Description { get; set; } = new();
        public string Icon { get; set; } = "Check";
    }

    public class CmsAmenity
    {
        public string? Key { get; set; }
        public string Icon { get; set; } = "Check";
        public LocalizedString Label { get; set; } = new();
        public LocalizedString Description { get; set; } = new();
        public bool Active { get; set; } = true;
    }

    public class AnnouncementContent
    {
        public bool Active { get; set; }
        public LocalizedString Text { get; set; } = new();
    }

    public class FaqItem
    {
        public LocalizedString Question { get; set; } = new();
        public LocalizedString Answer { get; set; } = new();
    }

    public class PoliciesContent
    {
        public LocalizedString Cancellation { get; set; } = new();
        public LocalizedString Terms { get; set; } = new();
        public LocalizedString Privacy { get; set; } = new();
    }

    public class UpdateContentRequest
    {
        public string ContentKey { get; set; } = "";
        public string ValueJson { get; set; } = "";
    }
}

