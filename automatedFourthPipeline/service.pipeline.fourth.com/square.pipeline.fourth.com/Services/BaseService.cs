using Square;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;

namespace square.pipeline.fourth.com.Services
{
    public abstract class BaseService
    {
        protected SquareClient _client;

        public BaseService(string apiToken, string baseUrl = null, HttpClient httpClient = null)
        {
            // Square's SDK initializes its HTTP client and origin in ClientOptions. Do not
            // overwrite those defaults with null when no test HTTP client or origin is supplied.
            var options = (string.IsNullOrWhiteSpace(baseUrl), httpClient == null) switch
            {
                (true, true) => new ClientOptions(),
                (true, false) => new ClientOptions { HttpClient = httpClient },
                (false, true) => new ClientOptions { BaseUrl = baseUrl },
                _ => new ClientOptions { BaseUrl = baseUrl, HttpClient = httpClient }
            };
            _client = new SquareClient(apiToken, options);
        }
    }
}
