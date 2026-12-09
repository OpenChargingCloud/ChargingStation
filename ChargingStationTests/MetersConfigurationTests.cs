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

using org.GraphDefined.Vanaheimr.Hermod;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

using cloud.charging.open.protocols.WWCP.Node.Configuration;

using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.Meters;

using cloud.charging.open.protocols.WWCP.Node.Modbus;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// How a meter is read, as the "meters" section and the Meters page say it;
    /// and a request asked by hand, as the page sends it. What a SunSpec
    /// meter's registers mean is in SunSpecDeviceTests.
    /// </summary>
    [TestFixture]
    public class MetersConfigurationTests
    {

        private static MeterConfiguration? MeterOf(JObject Entry)
        {

            Assert.That(MeterConfiguration.TryParse(Entry, "meters[0]", out var meter, out var error), Is.True, error);

            return meter;

        }

        private static String RefusalOf(JObject Entry)
        {

            Assert.That(MeterConfiguration.TryParse(Entry, "meters[0]", out _, out var error), Is.False, "it was taken");

            return error!;

        }

        private static JObject Entry(params JProperty[] Properties)

            => new (new JProperty("evse", 1), Properties);


        [Test]
        public void AHostAloneIsReadOnModbusTLSsPortAndUnitOneAsTheLeastIdentityAndWrittenAsNone()
        {

            var meter = MeterOf(Entry(new JProperty("host", " meter-a.local ")))!;

            Assert.That(meter.Endpoint,       Is.EqualTo(new MeterEndpoint("meter-a.local", IPPort.Parse(802), 1)));
            Assert.That(meter.ReadIdentity,   Is.Null);
            Assert.That(meter.WriteIdentity,  Is.Null);
            Assert.That(meter.Pins,           Is.Null);

        }

        [Test]
        public void WhatItIsGivenIsKeptAndWrittenBackAsGiven()
        {

            var meter = MeterOf(Entry(new JProperty("host",                "[fd00::5]"),
                                      new JProperty("port",                5802),
                                      new JProperty("unit",                7),
                                      new JProperty("identities",          new JObject(new JProperty("read", "AAAABBBBCCCCDDDD"), new JProperty("write", "1111222233334444"))),
                                      new JProperty("rootFingerprint",     new String('b', 64)),
                                      new JProperty("trustOnFirstUse",     "certificate")))!;

            var again = MeterOf(meter.ToJSON())!;

            Assert.That(meter.Endpoint,                  Is.EqualTo(new MeterEndpoint("fd00::5", IPPort.Parse(5802), 7)));
            Assert.That(meter.Endpoint.ToString(),       Is.EqualTo("[fd00::5]:5802, unit 7"));
            Assert.That(meter.Endpoint.Server,           Is.EqualTo("[fd00::5]:5802"));
            Assert.That(meter.ReadIdentity,              Is.EqualTo("aaaabbbbccccdddd"));
            Assert.That(meter.WriteIdentity,             Is.EqualTo("1111222233334444"));
            Assert.That(meter.Pins!.Roots,               Is.EqualTo(new[] { new String('b', 64) }));
            Assert.That(meter.Pins.TrustOnFirstUse,      Is.EqualTo(TrustOnFirstUse.Certificate));

            Assert.That(again,                           Is.EqualTo(meter with { Pins = again.Pins }));
            Assert.That(again.Pins!.SameAs(meter.Pins),  Is.True);

        }

        [TestCase("ssh://cs001@10.0.0.5:2222", "10.0.0.5",          2222)]
        [TestCase("wss://meter-a.local:2357/cs001", "meter-a.local", 2357)]
        [TestCase("ws://10.0.0.5/cs001",       "10.0.0.5",          80)]
        public void AURLOfAWebSocketOrOfSSHIsReadOverAConnectionAndWrittenBackAsAURL(String  URL,
                                                                                      String  Host,
                                                                                      Int32   Port)
        {

            var meter = MeterOf(Entry(new JProperty("url", URL), new JProperty("unit", 3)))!;

            var again = MeterOf(meter.ToJSON())!;

            Assert.Multiple(() => {
                Assert.That(meter.Endpoint.IsOverAConnection,   Is.True);
                Assert.That(meter.Endpoint.Over?.ToString(),    Is.EqualTo(URL));
                Assert.That(meter.Endpoint.Host,                Is.EqualTo(Host));
                Assert.That(meter.Endpoint.Port,                Is.EqualTo(IPPort.Parse((UInt16) Port)));
                Assert.That(meter.Endpoint.Unit,                Is.EqualTo(3));
                Assert.That(meter.ToJSON()["url"]?.Value<String>(), Is.EqualTo(URL));
                Assert.That(meter.ToJSON()["host"],             Is.Null, "A meter read at a URL is written with its URL alone.");
                Assert.That(again.Endpoint,                     Is.EqualTo(meter.Endpoint));
            });

        }

        [Test]
        public void AURLOfModbusTLSIsAHostAndAPort()
        {

            var meter = MeterOf(Entry(new JProperty("url", "mbaps://meter-a.local:5802")))!;

            Assert.Multiple(() => {
                Assert.That(meter.Endpoint,                    Is.EqualTo(new MeterEndpoint("meter-a.local", IPPort.Parse(5802), 1)));
                Assert.That(meter.Endpoint.IsOverAConnection,  Is.False);
            });

            Assert.That(MeterOf(Entry(new JProperty("url", "mbaps://meter-a.local")))!.Endpoint.Port, Is.EqualTo(MeterEndpoint.DefaultPort));

        }

        [Test]
        public void AURLBesidesAHostOrOfAnotherSchemeIsRefused()
        {

            Assert.That(RefusalOf(Entry(new JProperty("url", "ssh://cs001@10.0.0.5"), new JProperty("host", "10.0.0.5"))), Does.Contain("twice"));
            Assert.That(RefusalOf(Entry(new JProperty("url", "https://10.0.0.5"))),                                       Does.Contain("meters[0].url"));
            Assert.That(RefusalOf(Entry(new JProperty("url", 802))),                                                      Does.Contain("meters[0].url"));

        }

        [Test]
        public void ABlankHostIsNoMeterToReadOnAPageAndRefusedInTheFile()
        {

            Assert.That(MeterOf(Entry(new JProperty("host", "  "), new JProperty("port", 802))), Is.Null);

            Assert.That(MetersConfiguration.TryParse(new JArray(Entry(new JProperty("host", ""))), out _, out var error), Is.False);
            Assert.That(error, Does.Contain("no 'host'"));

        }

        [Test]
        public void WhatIsNoMeterToReadIsRefusedWithWhereAndWhy()
        {

            Assert.That(RefusalOf(Entry(new JProperty("host", "meter"),         new JProperty("port", 0))),      Does.Contain("'meters[0].port'"));
            Assert.That(RefusalOf(Entry(new JProperty("host", "meter"),         new JProperty("port", 70000))),  Does.Contain("'meters[0].port'"));
            Assert.That(RefusalOf(Entry(new JProperty("host", "meter"),         new JProperty("unit", 256))),    Does.Contain("'meters[0].unit'"));
            Assert.That(RefusalOf(Entry(new JProperty("host", "http://meter/"))),                                Does.Contain("no host"));
            Assert.That(RefusalOf(Entry(new JProperty("host", 42))),                                             Does.Contain("'meters[0].host'"));
            Assert.That(RefusalOf(Entry(new JProperty("host", "meter"),         new JProperty("identities", "read"))),
                        Does.Contain("'meters[0].identities'"));
            Assert.That(RefusalOf(Entry(new JProperty("host", "meter"),         new JProperty("identities", new JObject(new JProperty("write", 7))))),
                        Does.Contain("'meters[0].identities.write'"));
            Assert.That(RefusalOf(Entry(new JProperty("host", "meter"),         new JProperty("onMismatch", "record"))),
                        Does.Contain("held to none"));
            Assert.That(RefusalOf(new JObject(new JProperty("host", "meter"))),                                  Does.Contain("'meters[0].evse'"));

        }

        [Test]
        public void TheTariffAndTheEVSEIdSessionsAreSignedWithAreKeptAndWrittenBack()
        {

            var meter = MeterOf(Entry(new JProperty("host",        "meter"),
                                      new JProperty("tariffText",  " 001;EUR;0;35;5;30 "),
                                      new JProperty("evseId",      "DE*GEF*E0001*1")))!;

            Assert.Multiple(() => {
                Assert.That(meter.TariffText,                Is.EqualTo("001;EUR;0;35;5;30"));
                Assert.That(meter.EVSEId,                    Is.EqualTo("DE*GEF*E0001*1"));
                Assert.That(MeterOf(meter.ToJSON()),         Is.EqualTo(meter with { Pins = null }));
                Assert.That(MeterOf(Entry(new JProperty("host", "meter"), new JProperty("tariffText", " ")))!.TariffText,
                            Is.Null, "an empty tariff is none");
            });

        }

        [Test]
        public void ATariffOrAnEVSEIdAMeterHasNoRoomForOrCannotSignIsRefused()
        {

            Assert.Multiple(() => {
                Assert.That(RefusalOf(Entry(new JProperty("host", "meter"), new JProperty("tariffText", new String('x', 257)))),
                            Does.Contain("'meters[0].tariffText'").And.Contain("room for 256"));
                Assert.That(RefusalOf(Entry(new JProperty("host", "meter"), new JProperty("tariffText", "001;EUR\n;0"))),
                            Does.Contain("one line"));
                Assert.That(RefusalOf(Entry(new JProperty("host", "meter"), new JProperty("tariffText", 35))),
                            Does.Contain("must be a text"));
                Assert.That(RefusalOf(Entry(new JProperty("host", "meter"), new JProperty("evseId", "DE GEF E1"))),
                            Does.Contain("'meters[0].evseId'").And.Contain("one word"));
                Assert.That(RefusalOf(Entry(new JProperty("host", "meter"), new JProperty("evseId", new String('E', 81)))),
                            Does.Contain("room for 80"));
            });

        }

        [Test]
        public void TwoEntriesForOneEVSEAreRefused()
        {

            var twice = new JArray(Entry(new JProperty("host", "a")), Entry(new JProperty("host", "b")));

            Assert.That(MetersConfiguration.TryParse(twice, out _, out var error), Is.False);
            Assert.That(error, Does.Contain("'meters[1]'").And.Contain("EVSE 1"));

        }

        [Test]
        public void OnlyWhereItIsReadWhatItIsHeldToAndWhatItIsReadAsMakeItReadAnew()
        {

            var meter = MeterOf(Entry(new JProperty("host", "a")))!;

            Assert.That(meter.SameReadingAs(meter with { WriteIdentity = "1111222233334444" }),                         Is.True,  "the identity it is written with");
            Assert.That(meter.SameReadingAs(meter with { ReadIdentity  = "1111222233334444" }),                         Is.False, "the identity it is read with");
            Assert.That(meter.SameReadingAs(meter with { Endpoint      = meter.Endpoint with { Unit = 2 } }),           Is.False, "its unit");
            Assert.That(meter.SameReadingAs(meter with { Pins          = new ServerPins([ new String('c', 64) ], []) }), Is.False, "what it is held to");
            Assert.That(meter.SameReadingAs(null),                                                                      Is.False);

        }


        #region A request asked by hand

        private static ModbusRequest RequestOf(params JProperty[] Properties)
        {
            Assert.That(ModbusRequest.TryParse(new JObject(Properties), out var request, out var error), Is.True, error);
            return request!;
        }

        private static String RefusalOfRequest(params JProperty[] Properties)
        {
            Assert.That(ModbusRequest.TryParse(new JObject(Properties), out _, out var error), Is.False, "it was taken");
            return error!;
        }

        [Test]
        public void AReadIsAReadAndAWriteAWriteDownToTheBytes()
        {

            var holding  = RequestOf(new JProperty("function", 3),  new JProperty("address", 40000), new JProperty("count", 2));
            var input    = RequestOf(new JProperty("function", 4),  new JProperty("address", 30001), new JProperty("count", 1));
            var single   = RequestOf(new JProperty("function", 6),  new JProperty("address", 40094), new JProperty("value", 1));
            var several  = RequestOf(new JProperty("function", 16), new JProperty("address", 40094), new JProperty("values", new JArray(1, 0xCAFE)));

            Assert.That(holding.Operation,                         Is.EqualTo(ModbusOperation.Read));
            Assert.That(input.Operation,                           Is.EqualTo(ModbusOperation.Read));
            Assert.That(single.Operation,                          Is.EqualTo(ModbusOperation.Write));
            Assert.That(several.Operation,                         Is.EqualTo(ModbusOperation.Write));

            Assert.That(Convert.ToHexString(holding.ToPDU()),      Is.EqualTo("039C400002"));
            Assert.That(Convert.ToHexString(input.ToPDU()),        Is.EqualTo("0475310001"));
            Assert.That(Convert.ToHexString(single.ToPDU()),       Is.EqualTo("069C9E0001"));
            Assert.That(Convert.ToHexString(several.ToPDU()),      Is.EqualTo("109C9E0002040001CAFE"));

        }

        [Test]
        public void WhatIsNoRequestIsRefusedWithWhy()
        {

            Assert.That(RefusalOfRequest(new JProperty("function", 5),  new JProperty("address", 1),     new JProperty("count", 1)),   Does.Contain("Function 5"));
            Assert.That(RefusalOfRequest(new JProperty("function", 3),  new JProperty("address", 1),     new JProperty("count", 126)), Does.Contain("'count'"));
            Assert.That(RefusalOfRequest(new JProperty("function", 3),  new JProperty("address", 65535), new JProperty("count", 2)),   Does.Contain("past the last one"));
            Assert.That(RefusalOfRequest(new JProperty("function", 6),  new JProperty("address", 1),     new JProperty("value", -1)),  Does.Contain("'value'"));
            Assert.That(RefusalOfRequest(new JProperty("function", 16), new JProperty("address", 1),     new JProperty("values", new JArray())), Does.Contain("'values'"));
            Assert.That(RefusalOfRequest(new JProperty("function", 3),  new JProperty("count", 1)),                                    Does.Contain("'address'"));

        }

        #endregion

    }

}
