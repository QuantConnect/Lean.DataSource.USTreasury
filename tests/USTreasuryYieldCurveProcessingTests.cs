/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using QuantConnect.DataProcessing;

namespace QuantConnect.DataLibrary.Tests
{
    [TestFixture]
    public class USTreasuryYieldCurveProcessingTests
    {
        private string _directory;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), $"yieldcurve-{Guid.NewGuid()}");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }

        [Test]
        public void ArchivesCoverEveryYearSince1990()
        {
            CollectionAssert.AreEqual(new[] { "1990-2023" }, USTreasuryYieldCurveDownloader.GetArchiveNames(2023).ToArray());
            CollectionAssert.AreEqual(new[] { "1990-2023", "2024", "2025", "2026" }, USTreasuryYieldCurveDownloader.GetArchiveNames(2026).ToArray());
        }

        [Test]
        public void DownloadsEveryArchive()
        {
            var archiveNames = USTreasuryYieldCurveDownloader.GetArchiveNames(DateTime.Now.Year).ToList();
            var requests = new ConcurrentQueue<string>();
            // Treasury answers requests without a user agent with 404
            using var server = StartServer(requests, request => string.IsNullOrEmpty(request.UserAgent)
                ? (HttpStatusCode.NotFound, "Page not found")
                : (HttpStatusCode.OK, $"archive {request.Url.AbsolutePath}"));

            new USTreasuryYieldCurveDownloader(_directory, server.Url).Download();

            CollectionAssert.AreEqual(archiveNames.Select(name => $"/archives/par-yield-curve-rates-{name}.xml"), requests);
            foreach (var name in archiveNames)
            {
                Assert.AreEqual($"archive /archives/par-yield-curve-rates-{name}.xml", File.ReadAllText(Path.Combine(_directory, $"yieldcurverates_{name}.xml")));
            }
        }

        [Test]
        public void MissingArchiveFailsTheDownloadWithoutRetrying()
        {
            var requests = new ConcurrentQueue<string>();
            using var server = StartServer(requests, _ => (HttpStatusCode.NotFound, "Page not found"));

            var error = Assert.Throws<InvalidOperationException>(() => new USTreasuryYieldCurveDownloader(_directory, server.Url).Download());

            StringAssert.Contains("par-yield-curve-rates-1990-2023.xml", error.Message);
            Assert.AreEqual(1, requests.Count);
        }

        [Test]
        public void ServerErrorsFailTheDownloadAfterRetrying()
        {
            var requests = new ConcurrentQueue<string>();
            using var server = StartServer(requests, _ => (HttpStatusCode.InternalServerError, "error"));

            Assert.Throws<InvalidOperationException>(() => new USTreasuryYieldCurveDownloader(_directory, server.Url).Download());

            Assert.AreEqual(4, requests.Count);
        }

        [Test]
        public void ConvertsTheCombinedAndYearlyArchives()
        {
            var sourceDirectory = Path.Combine(_directory, "source");
            var destinationDirectory = Path.Combine(_directory, "destination");
            Directory.CreateDirectory(sourceDirectory);
            var expected = new[]
            {
                "19900102,,,7.83,,,,,,,,,8.00",
                "20231229,5.6,,5.37,,,,,,,,,4.03"
            }.ToList();
            File.WriteAllText(Path.Combine(sourceDirectory, "yieldcurverates_1990-2023.xml"), Feed(
                Entry("2023-12-29", "5.6", "5.37", "4.03"),
                Entry("1990-01-02", null, "7.83", "8.00")));
            foreach (var name in USTreasuryYieldCurveDownloader.GetArchiveNames(DateTime.Now.Year).Skip(1))
            {
                File.WriteAllText(Path.Combine(sourceDirectory, $"yieldcurverates_{name}.xml"), Feed(Entry($"{name}-01-02", "3.72", "3.65", "4.86")));
                expected.Add($"{name}0102,3.72,,3.65,,,,,,,,,4.86");
            }

            new USTreasuryYieldCurveConverter(sourceDirectory, destinationDirectory).Convert();

            CollectionAssert.AreEqual(expected, File.ReadAllLines(Path.Combine(destinationDirectory, "yieldcurverates.csv")));
        }

        private static string Feed(params string[] entries)
        {
            return "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\" ?>"
                + "<feed xmlns:d=\"http://schemas.microsoft.com/ado/2007/08/dataservices\" xmlns:m=\"http://schemas.microsoft.com/ado/2007/08/dataservices/metadata\" xmlns=\"http://www.w3.org/2005/Atom\">"
                + "<title type=\"text\">DailyTreasuryYieldCurveRateData</title>"
                + string.Concat(entries)
                + "</feed>";
        }

        // The archives carry tenors the converter doesn't publish, such as the 1.5 month one
        private static string Entry(string date, string oneMonth, string threeMonth, string thirtyYear)
        {
            var oneMonthElement = oneMonth is null ? "" : $"<d:BC_1MONTH m:type=\"Edm.Double\">{oneMonth}</d:BC_1MONTH>";
            return "<entry><content type=\"application/xml\"><m:properties>"
                + $"<d:NEW_DATE m:type=\"Edm.DateTime\">{date}T00:00:00</d:NEW_DATE>"
                + oneMonthElement
                + "<d:BC_1_5MONTH m:type=\"Edm.Double\">3.71</d:BC_1_5MONTH>"
                + $"<d:BC_3MONTH m:type=\"Edm.Double\">{threeMonth}</d:BC_3MONTH>"
                + $"<d:BC_30YEAR m:type=\"Edm.Double\">{thirtyYear}</d:BC_30YEAR>"
                + "</m:properties></content></entry>";
        }

        private static TestServer StartServer(ConcurrentQueue<string> requests, Func<HttpListenerRequest, (HttpStatusCode Status, string Body)> respond)
        {
            var portListener = new TcpListener(IPAddress.Loopback, 0);
            portListener.Start();
            var port = ((IPEndPoint)portListener.LocalEndpoint).Port;
            portListener.Stop();

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await listener.GetContextAsync();
                    }
                    catch (Exception) when (!listener.IsListening)
                    {
                        return;
                    }
                    requests.Enqueue(context.Request.Url.AbsolutePath);
                    var (status, body) = respond(context.Request);
                    var bytes = Encoding.UTF8.GetBytes(body);
                    context.Response.StatusCode = (int)status;
                    context.Response.OutputStream.Write(bytes);
                    context.Response.Close();
                }
            });
            return new TestServer(listener, $"http://127.0.0.1:{port}/archives");
        }

        private sealed class TestServer : IDisposable
        {
            private readonly HttpListener _listener;

            public string Url { get; }

            public TestServer(HttpListener listener, string url)
            {
                _listener = listener;
                Url = url;
            }

            public void Dispose()
            {
                _listener.Close();
            }
        }
    }
}
