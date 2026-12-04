using JobPortal.Application.DTOs.Candidate.Missing;
using JobPortal.Infrastructure.Persistence;
using JobPortal.Services.IImplement.ICandidate;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace JobPortal.Services.Implement.Candidate;

public class CandidateLocationService : ICandidateLocationService
{
    private readonly AppDbContext _context;
    private readonly ILogger<CandidateLocationService> _logger;
    private readonly IHttpClientFactory _httpFactory;

    // Re-resolve the place name only when the candidate has moved roughly this far.
    private const double ReGeocodeDistanceKm = 0.5;

    public CandidateLocationService(
        AppDbContext context,
        ILogger<CandidateLocationService> logger,
        IHttpClientFactory httpFactory)
    {
        _context = context;
        _logger = logger;
        _httpFactory = httpFactory;
    }

    public async Task<CandidateLocationResponseDto> GetLocationAsync(Guid candidateId)
    {
        var profile = await _context.CandidateProfiles
            .FirstOrDefaultAsync(x => x.CandidateId == candidateId);

        if (profile == null)
            return new CandidateLocationResponseDto
            {
                Success = false,
                Message = "Candidate profile not found."
            };

        return new CandidateLocationResponseDto
        {
            Success = true,
            Message = "Location retrieved.",
            Data = new CandidateLocationData
            {
                CandidateId = profile.CandidateId,
                Latitude = profile.CurrentLatitude,
                Longitude = profile.CurrentLongitude,
                PermissionGranted = profile.LocationPermissionGranted,
                Address = profile.CurrentLocationAddress,
                LocationUpdatedAt = profile.LocationUpdatedAt
            }
        };
    }

    public async Task<CandidateLocationResponseDto> UpdateLocationAsync(
        Guid candidateId,
        UpdateCandidateLocationRequestDto request)
    {
        var profile = await _context.CandidateProfiles
            .FirstOrDefaultAsync(x => x.CandidateId == candidateId);

        if (profile == null)
            return new CandidateLocationResponseDto
            {
                Success = false,
                Message = "Candidate profile not found."
            };

        var movedKm = (profile.CurrentLatitude.HasValue && profile.CurrentLongitude.HasValue)
            ? DistanceKm(profile.CurrentLatitude.Value, profile.CurrentLongitude.Value,
                         request.Latitude, request.Longitude)
            : double.MaxValue;

        if (!string.IsNullOrWhiteSpace(request.Address))
        {
            profile.CurrentLocationAddress = request.Address.Trim();
        }
        else if (string.IsNullOrWhiteSpace(profile.CurrentLocationAddress)
                 || profile.CurrentLocationAddress.Split(',').Length < 3   // older "City, State" rows: add the country
                 || movedKm > ReGeocodeDistanceKm)
        {
            // Best effort: never fail the location save because geocoding failed.
            var resolved = await ReverseGeocodeAsync(request.Latitude, request.Longitude);
            if (resolved != null) profile.CurrentLocationAddress = resolved;
        }

        profile.CurrentLatitude = request.Latitude;
        profile.CurrentLongitude = request.Longitude;
        profile.LocationPermissionGranted = request.PermissionGranted;
        profile.LocationUpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync();

        _logger.LogInformation(
            "Candidate {CandidateId} location synced at {UpdatedAt}",
            candidateId, profile.LocationUpdatedAt);

        return await GetLocationAsync(candidateId);
    }

    // Tries OpenStreetMap Nominatim first, then BigDataCloud as a backup.
    // Returns "City, State, Country" or null. Never throws.
    private async Task<string?> ReverseGeocodeAsync(double lat, double lng)
    {
        return await TryNominatimAsync(lat, lng) ?? await TryBigDataCloudAsync(lat, lng);
    }

    private async Task<string?> TryNominatimAsync(double lat, double lng)
    {
        try
        {
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(6);
            // Nominatim usage policy requires an identifying User-Agent.
            client.DefaultRequestHeaders.UserAgent.ParseAdd("JobPortal/1.0 (location lookup)");

            var url = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "https://nominatim.openstreetmap.org/reverse?format=jsonv2&zoom=10&addressdetails=1&lat={0}&lon={1}",
                lat, lng);

            using var resp = await client.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Nominatim reverse geocoding returned {Status}.", (int)resp.StatusCode);
                return null;
            }

            using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("address", out var a)) return null;

            string? Get(params string[] keys)
            {
                foreach (var k in keys)
                    if (a.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(v.GetString()))
                        return v.GetString();
                return null;
            }

            return JoinCityState(
                Get("city", "town", "village", "municipality", "suburb", "county", "state_district"),
                Get("state"),
                Get("country"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nominatim reverse geocoding failed.");
            return null;
        }
    }

    private async Task<string?> TryBigDataCloudAsync(double lat, double lng)
    {
        try
        {
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(6);

            var url = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "https://api.bigdatacloud.net/data/reverse-geocode-client?latitude={0}&longitude={1}&localityLanguage=en",
                lat, lng);

            using var resp = await client.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("BigDataCloud reverse geocoding returned {Status}.", (int)resp.StatusCode);
                return null;
            }

            using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            string? Get(string key) =>
                doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(v.GetString())
                    ? v.GetString() : null;

            return JoinCityState(Get("city") ?? Get("locality"), Get("principalSubdivision"), Get("countryName"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "BigDataCloud reverse geocoding failed.");
            return null;
        }
    }

    private static string? JoinCityState(string? city, string? state, string? country)
    {
        var parts = new[] { city, state, country }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return parts.Length == 0 ? null : string.Join(", ", parts);
    }

    private static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371.0;
        double ToRad(double d) => d * Math.PI / 180.0;
        var dLat = ToRad(lat2 - lat1);
        var dLon = ToRad(lon2 - lon1);
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(ToRad(lat1)) * Math.Cos(ToRad(lat2)) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Sqrt(h));
    }
}