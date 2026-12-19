using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using FlareSolverrSharp.Exceptions;
using FlareSolverrSharp.Types;
using FlareSolverrSharp.Utilities;

namespace FlareSolverrSharp.Solvers
{
    public class FlareSolverr
    {
        private static readonly SemaphoreLocker Locker = new SemaphoreLocker();
        private readonly Uri _flareSolverrUri;

        public int MaxTimeout = 60000;
        public string ProxyUrl = "";
        public string ProxyUsername = null;
        public string ProxyPassword = null;

        public FlareSolverr(string flareSolverrApiUrl)
        {
            var apiUrl = flareSolverrApiUrl;
            if (!apiUrl.EndsWith("/"))
            {
                apiUrl += "/";
            }

            _flareSolverrUri = new Uri(apiUrl + "v1");
        }

        public async Task<FlareSolverrResponse> Solve(HttpRequestMessage request, string sessionId = "")
        {
            return await SendFlareSolverrRequest(await GenerateFlareSolverrRequest(request, sessionId));
        }

        public async Task<FlareSolverrResponse> CreateSession()
        {
            var req = new FlareSolverrRequestGet
            {
                Cmd = "sessions.create",
                MaxTimeout = MaxTimeout,
                Proxy = GetProxy()
            };
            return await SendFlareSolverrRequest(GetSolverRequestContent(req));
        }

        public async Task<FlareSolverrResponse> ListSessions()
        {
            var req = new FlareSolverrRequestGet
            {
                Cmd = "sessions.list",
                MaxTimeout = MaxTimeout,
                Proxy = GetProxy()
            };
            return await SendFlareSolverrRequest(GetSolverRequestContent(req));
        }

        public async Task<FlareSolverrResponse> DestroySession(string sessionId)
        {
            var req = new FlareSolverrRequestGet
            {
                Cmd = "sessions.destroy",
                MaxTimeout = MaxTimeout,
                Proxy = GetProxy(),
                Session = sessionId
            };
            return await SendFlareSolverrRequest(GetSolverRequestContent(req));
        }

        private async Task<FlareSolverrResponse> SendFlareSolverrRequest(HttpContent flareSolverrRequest)
        {
            FlareSolverrResponse result = null;

            await Locker.LockAsync(async () =>
            {
                HttpResponseMessage response;
                using (var httpClient = new HttpClient())
                {
                    try
                    {
                        // wait 5 more seconds to make sure we return the FlareSolverr timeout message
                        httpClient.Timeout = TimeSpan.FromMilliseconds(MaxTimeout + 5000);
                        httpClient.DefaultRequestHeaders.Add("X-Jackett-Concurrency", SemaphoreLocker.MaxConcurrency.ToString());
                        response = await httpClient.PostAsync(_flareSolverrUri, flareSolverrRequest);
                    }
                    catch (HttpRequestException ex)
                    {
                        throw new FlareSolverrException("Error connecting to FlareSolverr server: " + ex, ex);
                    }
                    catch (Exception ex)
                    {
                        throw new FlareSolverrException("Exception: " + ex, ex);
                    }
                }

                using (response)
                {
                    // Check for divergence and memory warnings reported by Byparr / FlareSolverr
                    CheckConcurrencyHeaders(response);

                    // Don't try parsing if FlareSolverr hasn't returned 200 or 500
                    if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.InternalServerError)
                    {
                        throw new FlareSolverrException("HTTP StatusCode not 200 or 500. Status is :" + response.StatusCode);
                    }

                    try
                    {
                        result = await response.Content.ReadFromJsonAsync<FlareSolverrResponse>();
                    }
                    catch (Exception ex)
                    {
                        throw new FlareSolverrException("Error parsing response, check FlareSolverr. Response: " + await response.Content.ReadAsStringAsync(), ex);
                    }

                    try
                    {
                        Enum.TryParse(result.Status, true, out FlareSolverrStatusCode returnStatusCode);

                        if (returnStatusCode.Equals(FlareSolverrStatusCode.ok))
                        {
                            return result;
                        }

                        if (returnStatusCode.Equals(FlareSolverrStatusCode.warning))
                        {
                            throw new FlareSolverrException(
                                "FlareSolverr was able to process the request, but a captcha was detected. Message: "
                                + result.Message);
                        }

                        if (returnStatusCode.Equals(FlareSolverrStatusCode.error))
                        {
                            throw new FlareSolverrException(
                                "FlareSolverr was unable to process the request, please check FlareSolverr logs. Message: "
                                + result.Message);
                        }

                        throw new FlareSolverrException("Unable to map FlareSolverr returned status code, received code: "
                            + result.Status + ". Message: " + result.Message);
                    }
                    catch (ArgumentException ex)
                    {
                        throw new FlareSolverrException("Error parsing status code, check FlareSolverr log. Status: "
                                + result.Status + ". Message: " + result.Message, ex);
                    }
                }
            });

            return result;
        }

        private static void CheckConcurrencyHeaders(HttpResponseMessage response)
        {
            if (response == null)
                return;

            try
            {
                if (response.Headers.TryGetValues("X-Concurrency-Divergence", out var divergenceValues))
                {
                    foreach (var div in divergenceValues)
                    {
                        Console.WriteLine($"[FlareSolverrSharp Concurrency Divergence] {div}");
                    }
                }

                if (response.Headers.TryGetValues("X-Memory-Warning", out var memoryWarnings))
                {
                    foreach (var warn in memoryWarnings)
                    {
                        Console.WriteLine($"[FlareSolverrSharp Memory Warning] {warn}");
                    }
                }
            }
            catch
            {
                // Silently ignore header inspection failures
            }
        }

        private FlareSolverrRequestProxy GetProxy()
        {
            FlareSolverrRequestProxy proxy = null;
            if (!string.IsNullOrWhiteSpace(ProxyUrl))
            {
                proxy = new FlareSolverrRequestProxy
                {
                    Url = ProxyUrl,
                };
                if (!string.IsNullOrWhiteSpace(ProxyUsername))
                {
                    proxy.Username = ProxyUsername;
                };
                if (!string.IsNullOrWhiteSpace(ProxyPassword))
                {
                    proxy.Password = ProxyPassword;
                };
            }
            return proxy;
        }

        private HttpContent GetSolverRequestContent(FlareSolverrRequest request)
        {
            var payload = JsonSerializer.Serialize(request, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            });

            return new StringContent(payload, Encoding.UTF8, "application/json");
        }

        private async Task<HttpContent> GenerateFlareSolverrRequest(HttpRequestMessage request, string sessionId = "")
        {
            FlareSolverrRequest req;
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sessionId = null;
            }

            var url = request.RequestUri.ToString();

            var proxy = GetProxy();

            if (request.Method == HttpMethod.Get)
            {
                req = new FlareSolverrRequestGet
                {
                    Cmd = "request.get",
                    Url = url,
                    MaxTimeout = MaxTimeout,
                    Proxy = proxy,
                    Session = sessionId
                };
            }
            else if (request.Method == HttpMethod.Post)
            {
                // request.Content.GetType() doesn't work well when encoding != utf-8
                var contentMediaType = request.Content.Headers.ContentType?.MediaType.ToLowerInvariant() ?? "<null>";
                if (contentMediaType.Contains("application/x-www-form-urlencoded"))
                {
                    req = new FlareSolverrRequestPost
                    {
                        Cmd = "request.post",
                        Url = url,
                        PostData = await request.Content.ReadAsStringAsync(),
                        MaxTimeout = MaxTimeout,
                        Proxy = proxy,
                        Session = sessionId
                    };
                }
                else if (contentMediaType.Contains("multipart/form-data")
                         || contentMediaType.Contains("text/html"))
                {
                    //TODO Implement - check if we just need to pass the content-type with the relevant headers
                    throw new FlareSolverrException("Unimplemented POST Content-Type: " + contentMediaType);
                }
                else
                {
                    throw new FlareSolverrException("Unsupported POST Content-Type: " + contentMediaType);
                }
            }
            else
            {
                throw new FlareSolverrException("Unsupported HttpMethod: " + request.Method);
            }

            return GetSolverRequestContent(req);
        }
    }
}
