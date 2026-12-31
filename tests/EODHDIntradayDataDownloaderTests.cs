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
 *
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.DataProcessing;
using QuantConnect.Util;

namespace QuantConnect.DataLibrary.Tests;

[TestFixture]
public class EODHDIntradayDataDownloaderTests
{
    private static readonly Symbol _symbol = Symbol.Create("USDKRW", SecurityType.Forex, Market.Oanda);
    private static readonly DateTime _referenceDate = new(2024, 1, 2);

    [Test]
    public void RangeCoversTheDeploymentDate()
    {
        // The process date defaults to the deployment date: the range must not end before it starts
        var deploymentDate = new DateTime(2026, 12, 16);

        var endOfRange = EODHDIntradayDataDownloader.GetEndOfRange(deploymentDate);

        Assert.AreEqual(new DateTime(2026, 12, 16, 23, 59, 59), endOfRange);
        Assert.LessOrEqual(deploymentDate, endOfRange);
    }

    [Test]
    public void CopyStoredFilesSeedsTheOutputWithoutOverwriting()
    {
        // The data folder is read-only in production: the merge must start from a copy in the output folder
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var dataFolder = Path.Combine(root, "data");
        var outputFolder = Path.Combine(root, "output");
        var stored = new DateTime(2026, 12, 17);
        var written = new DateTime(2026, 12, 18);
        var missing = new DateTime(2026, 12, 19);
        try
        {
            string PathOf(string folder, DateTime date) => LeanData.GenerateZipFilePath(folder, _symbol, date, Resolution.Minute, TickType.Quote);
            foreach (var (folder, date, content) in new[] { (dataFolder, stored, "stored"), (dataFolder, written, "stored"), (outputFolder, written, "written") })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PathOf(folder, date)));
                File.WriteAllText(PathOf(folder, date), content);
            }

            EODHDIntradayDataDownloader.CopyStoredFiles(dataFolder, outputFolder, _symbol, [stored, stored, written, missing]);

            Assert.AreEqual("stored", File.ReadAllText(PathOf(outputFolder, stored)));
            Assert.AreEqual("written", File.ReadAllText(PathOf(outputFolder, written)));
            Assert.IsFalse(File.Exists(PathOf(outputFolder, missing)));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // New York time up to 2021-01-07, in winter and summer
    [TestCase("2020-01-14 12:00", "2020-01-14 17:00")]
    [TestCase("2020-07-15 12:00", "2020-07-15 16:00")]
    [TestCase("2021-01-07 23:59", "2021-01-08 04:59")]
    // UTC since then
    [TestCase("2021-01-08 00:00", "2021-01-08 00:00")]
    [TestCase("2021-07-14 12:00", "2021-07-14 12:00")]
    [TestCase("2026-12-16 12:00", "2026-12-16 12:00")]
    public void GetsUtcTime(string vendorTime, string expected)
    {
        Assert.AreEqual(Time.ParseDate(expected), EODHDIntradayDataDownloader.GetUtcTime(Time.ParseDate(vendorTime)));
    }

    [Test]
    public void RunWritesTheUtcDateAndKeepsTheStoredRows()
    {
        var date = new DateTime(2026, 12, 18);
        RunTest(date, [date, date.AddMinutes(1), date.AddDays(1).AddMinutes(-1)], (dataFolder, outputFolder, run) =>
        {
            // Stored by an earlier run: the row at 00:01 is downloaded again and the one at 00:02 is not
            var stored = GetPath(dataFolder, date);
            new LeanDataWriter(Resolution.Minute, _symbol, dataFolder, TickType.Quote)
                .Write([CreateBar(date.AddMinutes(1), 1000m), CreateBar(date.AddMinutes(2), 1000m)]);
            var storedContent = File.ReadAllBytes(stored);

            Assert.IsTrue(run());

            var rows = QuantConnect.Compression.ReadLines(GetPath(outputFolder, date)).Select(x => x.Split(',')).ToList();
            CollectionAssert.AreEqual(new[] { "0", "60000", "120000", "86340000" }, rows.Select(x => x[0]));
            CollectionAssert.AreEqual(new[] { "1300", "1300", "1000", "1300" }, rows.Select(x => x[4]));
            Assert.AreEqual(1, Directory.GetFiles(outputFolder, "*.zip", SearchOption.AllDirectories).Length);
            CollectionAssert.AreEqual(storedContent, File.ReadAllBytes(stored));
        });
    }

    [Test]
    public void RunFailsWhenTheDataIsNotWritten()
    {
        var date = new DateTime(2026, 12, 18);
        RunTest(date, [date], (_, outputFolder, run) =>
        {
            // The file can't be created because there is a folder with its name. LEAN logs the error but doesn't throw
            Directory.CreateDirectory(GetPath(outputFolder, date));

            Assert.IsFalse(run());
        });
    }

    [Test]
    public void RemoveOutliersKeepsRegularBars()
    {
        var bars = CreateDay(_referenceDate, 1300m, 500).ToList();

        var result = EODHDIntradayDataDownloader.RemoveOutliers(bars);

        CollectionAssert.AreEqual(bars, result);
    }

    [Test]
    public void RemoveOutliersDiscardsJunkPrint()
    {
        // The actual USDKRW 2024-01-02 case: an isolated 2.4 print on a day the pair traded around 1300
        var junk = CreateBar(_referenceDate.AddMinutes(324), 2.4m);
        var bars = CreateDay(_referenceDate, 1300m, 500).Prepend(junk).ToList();

        var result = EODHDIntradayDataDownloader.RemoveOutliers(bars);

        Assert.AreEqual(bars.Count - 1, result.Count);
        CollectionAssert.DoesNotContain(result, junk);
    }

    [TestCase(0)]
    [TestCase(-1300)]
    public void RemoveOutliersDiscardsNonPositivePrices(decimal price)
    {
        var junk = CreateBar(_referenceDate.AddMinutes(324), price);
        var bars = CreateDay(_referenceDate, 1300m, 500).Prepend(junk).ToList();

        var result = EODHDIntradayDataDownloader.RemoveOutliers(bars);

        Assert.AreEqual(bars.Count - 1, result.Count);
        CollectionAssert.DoesNotContain(result, junk);
    }

    [Test]
    public void RemoveOutliersKeepsGenuineIntradayMove()
    {
        // The widest genuine intraday move in the USDKRW history is about 10%, from 1121 to 1192 on 2010-05-20
        var bars = new List<QuoteBar>();
        for (var i = 0; i < 500; i++)
        {
            bars.Add(CreateBar(_referenceDate.AddMinutes(i), 1121m + i * 0.142m));
        }

        var result = EODHDIntradayDataDownloader.RemoveOutliers(bars);

        CollectionAssert.AreEqual(bars, result);
    }

    [Test]
    public void RemoveOutliersKeepsTrendAcrossTheWindow()
    {
        // A 120 day window can hold a large drift: each day is judged against its own median, not the window's
        var bars = new List<QuoteBar>();
        for (var day = 0; day < 120; day++)
        {
            bars.AddRange(CreateDay(_referenceDate.AddDays(day), 1000m + day * 5m, 100));
        }

        var result = EODHDIntradayDataDownloader.RemoveOutliers(bars);

        CollectionAssert.AreEqual(bars, result);
    }

    [Test]
    public void RemoveOutliersFallsBackToWindowMedianOnSparseDays()
    {
        // A junk print alone on a day has no daily median to be judged against: the window median is used
        var junk = CreateBar(_referenceDate.AddDays(1).AddMinutes(30), 2.4m);
        var bars = CreateDay(_referenceDate, 1300m, 500).Append(junk).ToList();

        var result = EODHDIntradayDataDownloader.RemoveOutliers(bars);

        Assert.AreEqual(bars.Count - 1, result.Count);
        CollectionAssert.DoesNotContain(result, junk);
    }

    [Test]
    public void RemoveOutliersKeepsChronologicalOrder()
    {
        var junk = CreateBar(_referenceDate.AddMinutes(324), 2.4m);
        var bars = CreateDay(_referenceDate, 1300m, 300)
            .Concat(CreateDay(_referenceDate.AddDays(1), 1310m, 300))
            .Prepend(junk)
            .ToList();

        var result = EODHDIntradayDataDownloader.RemoveOutliers(bars);

        CollectionAssert.AreEqual(result.OrderBy(x => x.Time).ToList(), result);
    }

    [Test]
    public void RemoveOutliersHandlesEmptyInput()
    {
        Assert.IsEmpty(EODHDIntradayDataDownloader.RemoveOutliers(new List<QuoteBar>()));
    }

    private static IEnumerable<QuoteBar> CreateDay(DateTime date, decimal price, int count)
    {
        // Alternating one tick around the given price keeps the median at it
        return Enumerable.Range(0, count).Select(i => CreateBar(date.AddMinutes(i), price + (i % 2 == 0 ? 0.01m : -0.01m)));
    }

    private static QuoteBar CreateBar(DateTime time, decimal price)
    {
        var bar = new Bar(price, price, price, price);
        return new QuoteBar(time, _symbol, bar, 0m, bar, 0m, Time.OneMinute);
    }

    private static string GetPath(string folder, DateTime date) => LeanData.GenerateZipFilePath(folder, _symbol, date, Resolution.Minute, TickType.Quote);

    /// <summary>
    /// Runs the downloader for a date in temporary folders, with a vendor response that has a bar at each of the given times
    /// </summary>
    private static void RunTest(DateTime date, DateTime[] vendorTimes, Action<string, string, Func<bool>> test)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var dataFolder = Path.Combine(root, "data");
        var outputFolder = Path.Combine(root, "output");
        try
        {
            var response = "[" + string.Join(",", vendorTimes.Select(time =>
                $"{{\"timestamp\":{new DateTimeOffset(time, TimeSpan.Zero).ToUnixTimeSeconds()},\"open\":1300,\"high\":1300,\"low\":1300,\"close\":1300}}")) + "]";
            using var downloader = new TestDownloader(dataFolder, outputFolder, date, response);
            test(dataFolder, outputFolder, () => downloader.Run(date).Result);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private class TestDownloader(string dataFolder, string outputFolder, DateTime date, string response)
        : EODHDIntradayDataDownloader(Path.Combine(outputFolder, "alternative"), dataFolder, outputFolder, "key", date, ["USDKRW.FOREX"])
    {
        protected override Task<string> HttpRequester(string url) => Task.FromResult(response);
    }
}
