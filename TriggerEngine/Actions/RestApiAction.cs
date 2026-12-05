using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VisualHFT.Commons.Helpers;

namespace VisualHFT.TriggerEngine.Actions
{
    /// <summary>
    /// Represents a REST API call that will be executed when a trigger fires.
    /// Supports dynamic payloads using placeholders (e.g. {{metric}}, {{value}}, etc.).
    /// </summary>
    public class RestApiAction
    {
        private static readonly log4net.ILog log =
            log4net.LogManager.GetLogger(typeof(RestApiAction));

        // 1 once a failure is reported; a send that succeeds sets it back to 0, so the next failure is reported again.
        private int _failing;

        public string Url { get; set; }                    // Destination API
        public string Method { get; set; } = "POST";       // POST or GET (for now)
        public string BodyTemplate { get; set; }           // JSON payload (e.g. includes {{metric}}, {{value}})
        public Dictionary<string, string> Headers { get; set; } = new();



        public async Task ExecuteAsync(string BodyTemplate, string ruleName = null)
        {
            try
            {
                using var httpClient = new HttpClient();

                string body = BodyTemplate;

                var content = new StringContent(body, Encoding.UTF8, "application/json");

                // Apply headers. Content-Type is a header of the body, which .NET refuses on the request: it sets the
                // body's content type instead.
                foreach (var header in Headers)
                {
                    if (string.Equals(header.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        content.Headers.ContentType = MediaTypeHeaderValue.Parse(header.Value);
                    else
                        httpClient.DefaultRequestHeaders.Add(header.Key, header.Value);
                }

                var response = await httpClient.PostAsync(Url, content);
                if (response.IsSuccessStatusCode)
                    Interlocked.Exchange(ref _failing, 0);
                else
                    ReportFailure(ruleName, $"HTTP {(int)response.StatusCode}");

                /*
                Console.WriteLine($"[RestApiAction] POST {response.StatusCode}: {Url}");
                if (Method.ToUpper() == "GET")
                {
                    // Assume body data goes in query string (optional enhancement)
                    string fullUrl = $"{Url}?plugin={plugin}&metric={metric}&value={value}&timestamp={Uri.EscapeDataString(timestamp.ToString("o"))}";
                    var response = await httpClient.GetAsync(fullUrl);
                    Console.WriteLine($"[RestApiAction] GET {response.StatusCode}: {fullUrl}");
                }
                else if (Method.ToUpper() == "POST")
                {
                    
                }
                else
                {
                    Console.WriteLine($"[RestApiAction] Unsupported method: {Method}");
                }
                */

            }
            catch (Exception ex)
            {
                // The exception's type only: its message can quote a header value.
                ReportFailure(ruleName, ex.GetType().Name);
            }
        }

        // One Warn line and one bell warning per run of failures. They name the receiver's host only: the path and the
        // query of a webhook address can carry a secret.
        private void ReportFailure(string ruleName, string reason)
        {
            if (Interlocked.Exchange(ref _failing, 1) == 1)
                return;

            string host = Uri.TryCreate(Url, UriKind.Absolute, out var uri) ? uri.Host : "an address that is not valid";
            string message = $"The webhook to {host} failed ({reason}). Later failures are not shown until a send succeeds.";
            log.Warn($"Alert rule '{ruleName}': {message}");
            HelperNotificationManager.Instance.AddNotification(ruleName, message, HelprNorificationManagerTypes.WARNING,
                HelprNorificationManagerCategories.TRIGGER_ENGINE);
        }
    }

}
