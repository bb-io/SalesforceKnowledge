namespace Apps.Salesforce.Cms.Extensions;

public static class DateTimeExtensions
{
    public static string ToSoqlDate(this DateTime date) => date.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
}