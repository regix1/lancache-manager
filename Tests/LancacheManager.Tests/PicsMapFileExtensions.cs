using System.Text;
using LancacheManager.Core.Services.SteamKit2;

namespace LancacheManager.Tests;

internal static class PicsMapFileExtensions
{
    public static void WritePicsJsonFile(this PicsDataService pics, string jsonContent)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(jsonContent));
        pics.WritePicsJsonFile(stream);
    }
}
