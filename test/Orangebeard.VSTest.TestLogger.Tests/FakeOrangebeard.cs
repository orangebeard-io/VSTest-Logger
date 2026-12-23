using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Orangebeard.VSTest.TestLogger.Tests
{
    /// <summary>Accepts everything a listener sends, and remembers it.</summary>
    internal sealed class FakeOrangebeard : IDisposable
    {
        internal sealed class Request
        {
            public string Path;
            public string Text;
            public string Answer;
            public JObject Body => JObject.Parse(Text);
        }

        private readonly HttpListener _listener = new HttpListener();
        private readonly ConcurrentQueue<Request> _requests = new ConcurrentQueue<Request>();

        public string Endpoint { get; }

        public FakeOrangebeard()
        {
            Endpoint = $"http://localhost:{FreePort()}";
            _listener.Prefixes.Add(Endpoint + "/");
            _listener.Start();
            _ = Task.Run(Serve);
        }

        public List<Request> To(string path) => _requests.Where(r => r.Path.StartsWith(path)).ToList();

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private async Task Serve()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return; // stopped
                }

                _ = Task.Run(() => Answer(context));
            }
        }

        private void Answer(HttpListenerContext context)
        {
            string text;
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
            {
                text = reader.ReadToEnd();
            }

            var path = context.Request.Url.AbsolutePath;
            path = path.Substring(path.IndexOf("/unit-test/", StringComparison.Ordinal) + "/unit-test/".Length);
            var answer = "";
            if (path == "suite/start")
            {
                answer = new JArray(JObject.Parse(text)["suiteNames"].Select(name => new JObject
                {
                    ["suiteUUID"] = Guid.NewGuid().ToString(), ["localSuiteName"] = name
                })).ToString();
            }
            else if (context.Request.HttpMethod == "POST")
            {
                answer = $"\"{Guid.NewGuid()}\"";
            }

            _requests.Enqueue(new Request { Path = path, Text = text, Answer = answer.Trim('"') });
            var bytes = Encoding.UTF8.GetBytes(answer);
            context.Response.ContentType = "application/json";
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }

        public void Dispose() => _listener.Close();
    }
}
