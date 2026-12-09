namespace JobPortal.Services.Implement
{
    /// <summary>Helpers for serving private files through authenticated endpoints.</summary>
    public static class SecureFileTypes
    {
        public static string ContentTypeFor(string? keyOrFileName)
        {
            var ext = Path.GetExtension(keyOrFileName ?? string.Empty).ToLowerInvariant();
            return ext switch
            {
                ".pdf" => "application/pdf",
                ".png" => "image/png",
                ".jpg" => "image/jpeg",
                ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                _ => "application/octet-stream"
            };
        }

        /// <summary>
        /// Turns a stored public URL (http://host/uploads/education/x.pdf or /uploads/...)
        /// into the storage key ("education/x.pdf"). Returns null if it can't be derived.
        /// </summary>
        public static string? KeyFromUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            var path = url;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                path = uri.AbsolutePath;

            const string marker = "/uploads/";
            var i = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            var key = i >= 0 ? path[(i + marker.Length)..] : path.TrimStart('/');
            key = Uri.UnescapeDataString(key);

            return string.IsNullOrWhiteSpace(key) || key.Contains("..") ? null : key;
        }
    }
}