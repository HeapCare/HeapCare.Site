namespace HeapCare.Site.Services.Email;

public sealed class ZohoMailOptions
{
    public const string SectionName = "ZohoMail";

    public bool Enabled { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public string SenderAddress { get; set; } = "team@heapcare.in";
    public string TokenEndpoint { get; set; } = "https://accounts.zoho.in/oauth/v2/token";
    public string ApiBaseUrl { get; set; } = "https://mail.zoho.in";

    public void ValidateForSend()
    {
        if (!Enabled) throw new InvalidOperationException("ZohoMail:Enabled is false.");
        if (string.IsNullOrWhiteSpace(ClientId) ||
            string.IsNullOrWhiteSpace(ClientSecret) ||
            string.IsNullOrWhiteSpace(RefreshToken) ||
            string.IsNullOrWhiteSpace(SenderAddress))
            throw new InvalidOperationException("Zoho Mail OAuth credentials and SenderAddress are required.");
    }
}
