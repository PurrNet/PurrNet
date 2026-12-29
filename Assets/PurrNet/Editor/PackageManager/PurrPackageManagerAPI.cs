using System;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine.Networking;

namespace PurrNet.Editor
{
    public static class PurrPackageManagerAPI
    {
        private const string BaseUrl = "https://purrnet.dev/api";

        public static async Task<Result<PackagesResponse>> GetPackages(string apiKey)
        {
            return await SendRequest<PackagesResponse>($"{BaseUrl}/packages", apiKey);
        }

        public static async Task<Result<EntitlementsResponse>> GetEntitlements(string apiKey)
        {
            return await SendRequest<EntitlementsResponse>($"{BaseUrl}/entitlements", apiKey);
        }

        public static async Task<Result<UserInfo>> GetMe(string apiKey)
        {
            return await SendRequest<UserInfo>($"{BaseUrl}/me", apiKey);
        }

        internal static async Task<Result<UserInfo>> GetMe(string apiKey, int timeoutSeconds)
        {
            return await SendRequest<UserInfo>($"{BaseUrl}/me", apiKey, timeoutSeconds);
        }

        public static async Task<Result<PackageRegistrationResponse>> RegisterPackage(
            string apiKey, PackageRegistrationRequest registration)
        {
            return await SendJsonRequest<PackageRegistrationResponse>(
                $"{BaseUrl}/admin/packages", UnityWebRequest.kHttpVerbPOST, apiKey, registration);
        }

        internal static Task<Result<FreeOfferResponse>> GetFreeOffer() =>
            SendRequest<FreeOfferResponse>($"{BaseUrl}/services/free-offer", null, 10);

        public static async Task<Result<DownloadResponse>> GetDownloadUrl(string apiKey, string packageId, string versionId)
        {
            var url = $"{BaseUrl}/packages/{packageId}/download?versionId={versionId}";
            return await SendRequest<DownloadResponse>(url, apiKey);
        }

        /// <summary>
        /// The same file as GetDownloadUrl's link, sent by purrnet.dev for networks that cannot reach GitHub's file host.
        /// </summary>
        internal static string GetFallbackFileUrl(string packageId, string versionId) =>
            $"{BaseUrl}/packages/{packageId}/file?versionId={versionId}";

        public static Task<Result<string>> DownloadFile(string url, string destPath) =>
            DownloadFile(url, destPath, null, null);

        /// <param name="onProgress">Gets the bytes received and the file's size (0 while unknown). Returns true to cancel.</param>
        /// <param name="stallSeconds">Gives up once no data has arrived for this long.</param>
        internal static async Task<Result<string>> DownloadFile(string url, string destPath, string apiKey,
            Func<ulong, ulong, bool> onProgress, double stallSeconds = 30)
        {
            try
            {
                using var request = UnityWebRequest.Get(url);
                request.downloadHandler = new DownloadHandlerFile(destPath)
                {
                    removeFileOnAbort = true
                };

                if (!string.IsNullOrEmpty(apiKey))
                    request.SetRequestHeader("Authorization", "Bearer " + apiKey);

                var operation = request.SendWebRequest();
                ulong received = 0;
                double idleSeconds = 0;
                var lastPoll = EditorApplication.timeSinceStartup;

                while (!operation.isDone)
                {
                    await Task.Delay(100);

                    // A frozen Editor is not a stalled download, so one poll never counts for more than a second.
                    var now = EditorApplication.timeSinceStartup;
                    idleSeconds = request.downloadedBytes == received
                        ? idleSeconds + Math.Min(now - lastPoll, 1)
                        : 0;
                    lastPoll = now;
                    received = request.downloadedBytes;

                    ulong.TryParse(request.GetResponseHeader("Content-Length"), out var total);
                    if (onProgress != null && onProgress(received, total))
                    {
                        request.Abort();
                        return Result<string>.Fail("Download cancelled.");
                    }

                    if (!operation.isDone && idleSeconds >= stallSeconds)
                    {
                        request.Abort();
                        return Result<string>.Fail($"No data arrived for {stallSeconds:0} seconds.");
                    }
                }

                if (request.result != UnityWebRequest.Result.Success)
                    return Result<string>.Fail(request.error);

                return Result<string>.Ok(destPath);
            }
            catch (Exception e)
            {
                return Result<string>.Fail(e.Message);
            }
        }

        private static Task SendWebRequestAsync(UnityWebRequest request)
        {
            var tcs = new TaskCompletionSource<bool>();
            var operation = request.SendWebRequest();
            operation.completed += _ => tcs.TrySetResult(true);
            return tcs.Task;
        }

        private static async Task<Result<T>> SendRequest<T>(string url, string apiKey, int timeoutSeconds = 0)
        {
            try
            {
                using var request = UnityWebRequest.Get(url);
                request.timeout = timeoutSeconds;

                if (!string.IsNullOrEmpty(apiKey))
                    request.SetRequestHeader("Authorization", "Bearer " + apiKey);

                await SendWebRequestAsync(request);

                if (request.result != UnityWebRequest.Result.Success)
                {
                    string errorMsg = request.error;
                    try
                    {
                        var apiError = JsonConvert.DeserializeObject<ApiError>(request.downloadHandler.text);
                        string serverError = apiError?.Error ?? apiError?.Message;
                        if (!string.IsNullOrEmpty(serverError))
                            errorMsg = serverError;
                    }
                    catch
                    {
                        // use the original error
                    }

                    return Result<T>.Fail(errorMsg);
                }

                var result = JsonConvert.DeserializeObject<T>(request.downloadHandler.text);
                return Result<T>.Ok(result);
            }
            catch (Exception e)
            {
                return Result<T>.Fail(e.Message);
            }
        }

        private static async Task<Result<T>> SendJsonRequest<T>(string url, string method, string apiKey, object body)
        {
            try
            {
                using var request = new UnityWebRequest(url, method)
                {
                    downloadHandler = new DownloadHandlerBuffer(),
                    uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body)))
                };
                request.SetRequestHeader("Content-Type", "application/json");
                if (!string.IsNullOrEmpty(apiKey))
                    request.SetRequestHeader("Authorization", "Bearer " + apiKey);

                await SendWebRequestAsync(request);

                if (request.result != UnityWebRequest.Result.Success)
                {
                    string errorMsg = request.error;
                    try
                    {
                        var apiError = JsonConvert.DeserializeObject<ApiError>(request.downloadHandler.text);
                        string serverError = apiError?.Error ?? apiError?.Message;
                        if (!string.IsNullOrEmpty(serverError))
                            errorMsg = serverError;
                    }
                    catch
                    {
                        // use the original error
                    }

                    return Result<T>.Fail(errorMsg);
                }

                var result = JsonConvert.DeserializeObject<T>(request.downloadHandler.text);
                return Result<T>.Ok(result);
            }
            catch (Exception e)
            {
                return Result<T>.Fail(e.Message);
            }
        }
    }
}
