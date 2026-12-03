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

using QuantConnect.Logging;
using QuantConnect.Util;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;

namespace QuantConnect.DataProcessing
{
    public class USTreasuryYieldCurveDownloader
    {
        /// <summary>Treasury's daily par yield curve archives, one XML file per <see cref="GetArchiveNames"/> name</summary>
        public const string ArchiveUrl = "https://home.treasury.gov/resource-center/data-chart-center/interest-rates/daily-treasury-rate-archives";

        private readonly DirectoryInfo _destinationDirectory;
        private readonly string _archiveUrl;
        private readonly RateGate _rateGate;
        private readonly int _retries = 5;

        /// <summary>
        /// Creates a downloader
        /// </summary>
        /// <param name="destinationDirectory">Folder the archives are written to</param>
        /// <param name="archiveUrl">Address of the archives, injectable for tests</param>
        public USTreasuryYieldCurveDownloader(string destinationDirectory, string archiveUrl = ArchiveUrl)
        {
            _destinationDirectory = new DirectoryInfo(destinationDirectory);
            _archiveUrl = archiveUrl;
            _destinationDirectory.Create();
            // Let's be gentle with government websites that might rely on legacy technology
            _rateGate = new RateGate(1, TimeSpan.FromSeconds(1));
        }

        /// <summary>
        /// Names of the archives holding every year from 1990 to the given one: Treasury keeps 1990 to 2023 in a
        /// single file and each later year in its own
        /// </summary>
        public static IEnumerable<string> GetArchiveNames(int lastYear)
        {
            yield return "1990-2023";
            for (var year = 2024; year <= lastYear; year++)
            {
                yield return year.ToStringInvariant();
            }
        }

        /// <summary>
        /// Downloads all available yield curve data
        /// </summary>
        public void Download()
        {
            Log.Trace($"USTreasuryYieldCurveRateDownloader.Download(): Downloading yield curve data");

            for (var retry = 1; retry < _retries; retry++)
            {
                try
                {
                    foreach (var archiveName in GetArchiveNames(DateTime.Now.Year))
                    {
                        var tempFilePath = new FileInfo(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.tmp"));
                        var finalPath = new FileInfo(Path.Combine(_destinationDirectory.FullName, $"yieldcurverates_{archiveName}.xml"));

                        using (var client = new WebClient())
                        {
                            client.Headers.Add(HttpRequestHeader.UserAgent, USTreasuryAuctionsDownloader.UserAgent);
                            _rateGate.WaitToProceed();

                            Log.Trace($"USTreasuryYieldCurveRateDownloader.Download(): Downloading yield curve data to: {tempFilePath.FullName}");
                            client.DownloadFile($"{_archiveUrl}/par-yield-curve-rates-{archiveName}.xml", tempFilePath.FullName);

                            if (finalPath.Exists)
                            {
                                Log.Trace($"USTreasuryYieldCurveRateDownloader.Downlaod(): Deleting existing file: {finalPath.FullName}");
                                finalPath.Delete();
                            }

                            Log.Trace($"USTreasuryYieldCurveRateDownloader.Download(): Moving file from: {tempFilePath.FullName} - to: {finalPath.FullName}");
                            tempFilePath.MoveTo(finalPath.FullName);

                            Log.Trace("USTreasuryYieldCurveRateDownloader.Download(): Successfully downloaded yield curve data");
                        }
                    }
                    
                    return;
                }
                catch (WebException e)
                {
                    var response = (HttpWebResponse) e.Response;
                    if (response == null)
                    {
                        Log.Error($"USTreasuryYieldCurveRateDownloader.Download(): Response was null. Retrying ({retry}/{_retries})");
                        continue;
                    }

                    // A missing archive stays missing, so retrying it only delays the failure
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        throw new InvalidOperationException($"USTreasuryYieldCurveRateDownloader.Download(): Treasury has no archive at {response.ResponseUri}", e);
                    }

                    Log.Error(e, $"USTreasuryYieldCurveRateDownloader.Download(): Web client error with status code {(int)response.StatusCode} - Retrying ({retry}/{_retries})");
                }
                catch (Exception e)
                {
                    Log.Error(e, $"Unknown error occured. Retrying ({retry}/{_retries})");
                }
            }

            throw new InvalidOperationException($"USTreasuryYieldCurveRateDownloader.Download(): failed to download the yield curve data after {_retries - 1} attempts");
        }
    }
}
