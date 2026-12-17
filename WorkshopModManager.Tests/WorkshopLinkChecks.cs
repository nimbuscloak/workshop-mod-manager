using WorkshopModManager;

internal static class WorkshopLinkChecks
{
    public static void Run()
    {
        const ulong id = SteamLibrary.Zed;
        foreach (var input in new[]
        {
            $" {id} ",
            $"https://steamcommunity.com/sharedfiles/filedetails/?searchtext=zed&id={id}",
            $"http://www.steamcommunity.com/workshop/filedetails?id={id}#details",
            SteamWorkshopLink.ClientAddress(id)
        })
        {
            if (!SteamWorkshopLink.TryReadId(input, out var actual) || actual != id)
                throw new Exception($"Supported Workshop link could not be read: {input}");
        }

        foreach (var input in new[]
        {
            "0", "-1", "18446744073709551616",
            "https://steamcommunity.com.other.example/sharedfiles/filedetails/?id=123",
            "https://someone@steamcommunity.com/sharedfiles/filedetails/?id=123",
            "https://steamcommunity.com/sharedfiles/filedetails/?id=123&id=456",
            "https://steamcommunity.com/profiles/123?id=456",
            "steam://run/730"
        })
        {
            if (SteamWorkshopLink.TryReadId(input, out _))
                throw new Exception($"Invalid Workshop link was accepted: {input}");
        }
        Console.WriteLine("PASS · Workshop IDs, supported Steam links and rejected ambiguous URLs.");
    }
}
