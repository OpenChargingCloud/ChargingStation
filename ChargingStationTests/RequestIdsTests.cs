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

using System.Collections.Concurrent;

using NUnit.Framework;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// Every request the station sends has an id of its own, over OCPP 2.1 and
    /// OCPP 1.6, however many it sends at once.
    /// </summary>
    /// <remarks>
    /// Once a CSMS and its successor both accepted the station, it told both
    /// how its EVSEs stand at the same moment - and both StatusNotifications
    /// could get the same request id: the counter of the OCPP adapter was
    /// incremented, and then read again. The answer of one back end was taken
    /// for the other's, and everything after it to the other waited for its
    /// timeout - a heartbeat that back end asked for among it.
    /// </remarks>
    [TestFixture]
    public class RequestIdsTests
    {

        #region Data

        private String            directory  = "";
        private ChargingStation?  station;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeAStation()
        {
            directory  = TestStations.TemporaryDirectory("request-ids");
            station    = TestStations.New(directory, TestStations.Offline);
        }

        [TearDown]
        public async Task TakeItAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            station = null;

            TestStations.Remove(directory);

        }

        #endregion


        #region (private static) Twice(NextRequestId)

        /// <summary>
        /// How many of the request ids made at once by 16 threads were given
        /// out more than once.
        /// </summary>
        private static Int32 Twice(Func<String> NextRequestId)
        {

            const Int32 threads    = 16;
            const Int32 perThread  = 20_000;

            var ids    = new ConcurrentBag<String>();
            var start  = new Barrier(threads);

            var workers = Enumerable.Range(0, threads).
                              Select(_ => new Thread(() => {

                                  var mine = new List<String>(perThread);

                                  start.SignalAndWait();

                                  for (var i = 0; i < perThread; i++)
                                      mine.Add(NextRequestId());

                                  foreach (var id in mine)
                                      ids.Add(id);

                              })).
                              ToArray();

            foreach (var worker in workers)
                worker.Start();

            foreach (var worker in workers)
                worker.Join();

            return ids.GroupBy(id => id).Count(group => group.Count() > 1);

        }

        #endregion


        #region RequestIdsMadeAtOnce_AreAllDifferent()

        [Test]
        public void RequestIdsMadeAtOnce_AreAllDifferent()
        {

            Assert.Multiple(() => {
                Assert.That(Twice(() => station!.OCPPv2_1Node.OCPP.NextRequestId.ToString()), Is.Zero, "OCPP 2.1");
                Assert.That(Twice(() => station!.OCPPv1_6Node.OCPP.NextRequestId.ToString()), Is.Zero, "OCPP 1.6");
            });

        }

        #endregion

    }

}
