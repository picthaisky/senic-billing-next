using Microsoft.Extensions.Configuration;

namespace SenicBilling.Infrastructure.Storage;

/// <summary>
/// The MinIO credentials from configuration (<c>Minio:AccessKey</c>, <c>Minio:SecretKey</c>;
/// docker-compose.yml sets them from MINIO_ROOT_USER and MINIO_ROOT_PASSWORD). There is no
/// built-in pair: when one is missing the application still starts, with a pair made up for
/// this process that no server accepts, so file storage fails until real values are set.
/// </summary>
public sealed record StorageCredentials(string AccessKey, string SecretKey, bool Configured)
{
    public static StorageCredentials Resolve(IConfiguration configuration)
    {
        var accessKey = configuration["Minio:AccessKey"];
        var secretKey = configuration["Minio:SecretKey"];
        if (!string.IsNullOrWhiteSpace(accessKey) && !string.IsNullOrWhiteSpace(secretKey))
            return new StorageCredentials(accessKey, secretKey, true);

        return new StorageCredentials("unset-" + Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), false);
    }
}
