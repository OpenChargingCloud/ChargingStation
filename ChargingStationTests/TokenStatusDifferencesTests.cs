/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of ChargingStation <https://github.com/OpenChargingCloud/ChargingStation>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using cloud.charging.open.ChargingStation.Transactions;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// Where a back end told copies of a transaction says of its token other
    /// than its owner (Node-Connections-Concept.md, section 3.6.10, point 9):
    /// one file per day, kept for thirty days.
    /// </summary>
    [TestFixture]
    public class TokenStatusDifferencesTests
    {

        private String directory = "";

        [SetUp]
        public void SetUp()
            => directory = TestStations.TemporaryDirectory("token-status-differences");

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }

        private static TokenStatusDifference At(DateTimeOffset At, String Transaction = "t1", String Peer = "observer")

            => new (At, Transaction, 1, "ISO14443", "AABBCCDD", "csms", "Accepted", Peer, "Invalid");


        /// <summary>
        /// Each difference goes into the file of its day (UTC) and is read
        /// back as it was, the newest first.
        /// </summary>
        [Test]
        public void ADifference_GoesIntoTheFileOfItsDay_AndIsReadBack()
        {

            var differences = new TokenStatusDifferences(directory);
            var day1        = new DateTimeOffset(2026, 12, 10, 23, 30, 0, TimeSpan.Zero);
            var day2        = day1.AddHours(1);

            differences.Add(At(day1, "t1"));
            differences.Add(At(day2, "t2", "successor"));

            var read = differences.Since(day1.AddDays(-1));

            Assert.Multiple(() => {
                Assert.That(Directory.GetFiles(directory).Select(Path.GetFileName).Order(),
                            Is.EqualTo(new[] { "2026-12-10.jsonl", "2026-12-11.jsonl" }));
                Assert.That(read,                Is.EqualTo(new[] { At(day2, "t2", "successor"), At(day1, "t1") }));
                Assert.That(differences.Since(day2), Is.EqualTo(new[] { At(day2, "t2", "successor") }), "what is older than asked for is read");
            });

        }

        /// <summary>
        /// A file of a day more than thirty days before the newest difference
        /// is let go of; one of thirty days ago is kept; anything else in the
        /// directory is left alone.
        /// </summary>
        [Test]
        public void TheFilesOlderThanThirtyDays_AreLetGoOf_WhenADifferenceIsAdded()
        {

            var differences = new TokenStatusDifferences(directory);
            var now         = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

            differences.Add(At(now.AddDays(-31), "old"));
            differences.Add(At(now.AddDays(-30), "kept"));

            File.WriteAllText(Path.Combine(directory, "README.txt"), "not a day");

            differences.Add(At(now, "new"));

            Assert.Multiple(() => {
                Assert.That(Directory.GetFiles(directory).Select(Path.GetFileName).Order(),
                            Is.EqualTo(new[] { "2026-11-12.jsonl", "2026-12-12.jsonl", "README.txt" }));
                Assert.That(differences.Since(DateTimeOffset.MinValue).Select(difference => difference.Transaction),
                            Is.EqualTo(new[] { "new", "kept" }));
            });

        }

    }


    /// <summary>
    /// The differences kept, over the API: all of them, those of one peer -
    /// as owner or as the back end told copies - and none of a peer that
    /// has none; nothing older than thirty days.
    /// </summary>
    [TestFixture]
    public class TokenStatusDifferencesAPITests : AChargingStationTests
    {

        [Test]
        public async Task TheAPI_SaysTheDifferences_OfAllOrOfOnePeer()
        {

            var now = DateTimeOffset.UtcNow;

            Station.TokenStatusDifferences.Add(new (now.AddDays(-31), "too-old", 1, "ISO14443", "AABBCCDD", "csms", "Accepted", "observer",  "Invalid"));
            Station.TokenStatusDifferences.Add(new (now.AddHours(-2), "t1",      1, "ISO14443", "AABBCCDD", "csms", "Accepted", "observer",  "Invalid"));
            Station.TokenStatusDifferences.Add(new (now.AddHours(-1), "t2",      2, "ISO14443", "11223344", "csms", "Accepted", "successor", "Blocked"));

            using var http = await SignedIn();

            var all       = await GetJSON(http, "api/v1/transactions/tokenStatusDifferences");
            var observer  = await GetJSON(http, "api/v1/transactions/tokenStatusDifferences?peer=observer");
            var owner     = await GetJSON(http, "api/v1/transactions/tokenStatusDifferences?peer=csms");
            var nobody    = await GetJSON(http, "api/v1/transactions/tokenStatusDifferences?peer=nobody");

            static String[] Transactions(JObject JSON)
                => [.. JSON["differences"]!.Select(difference => difference.Value<String>("transaction")!)];

            Assert.Multiple(() => {
                Assert.That(all.Value<Int32>("keptDays"),  Is.EqualTo(30));
                Assert.That(Transactions(all),             Is.EqualTo(new[] { "t2", "t1" }));
                Assert.That(Transactions(observer),        Is.EqualTo(new[] { "t1" }));
                Assert.That(Transactions(owner),           Is.EqualTo(new[] { "t2", "t1" }));
                Assert.That(Transactions(nobody),          Is.Empty);
                Assert.That(observer["differences"]![0]!.Value<String>("peerStatus"), Is.EqualTo("Invalid"));
            });

        }

    }

}
