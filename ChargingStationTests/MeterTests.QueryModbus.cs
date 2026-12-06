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

using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.OCPP.Node;

using cloud.charging.open.ChargingStation.CommandLine;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// QueryModbus (white paper "QueryModbus"): one Modbus request to the meter
    /// of an EVSE, as the station talks to it or signed in otherwise, with the
    /// answer OCPP gets - and the reasons nothing is sent.
    /// </summary>
    public partial class MeterTests
    {

        #region (helper) Query(...)

        private static ModbusQuery Query(UInt32                   EVSE,
                                         Int64                    Function,
                                         Int64                    Address,
                                         Int64?                   Count          = null,
                                         Int64[]?                 Values         = null,
                                         String?                  Identity       = null,
                                         ModbusQueryCredentials?  Credentials    = null,
                                         Boolean                  NewConnection  = false,
                                         Int64?                   Unit           = null,
                                         TimeSpan?                Timeout        = null)

            => new (EVSE, Function, Address, Count, Values, Unit, Identity, Credentials, NewConnection, Timeout, "test");

        private async Task<(String ReadOnly, String GridService)> TheMeterOfEVSE2IsRead()
        {

            var readOnly    = ImportIdentity(SunSpecRoles.ReadOnly);
            var gridService = ImportIdentity(SunSpecRoles.GridService);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(2, "127.0.0.1", meterB.Port, Identities(readOnly, gridService));

            return (readOnly, gridService);

        }

        #endregion


        #region Over Modbus/TLS

        /// <summary>
        /// A read as configured: the registers, whom the station showed the
        /// meter, and what it made of the meter's certificate.
        /// </summary>
        [Test]
        public async Task QueryModbus_AReadAsConfigured_IsAnsweredWithTheRegistersAndWhoAskedWhom()
        {

            await TheMeterOfEVSE2IsRead();

            var result = await Station.QueryModbusAsync(Query(2, 3, 40000, Count: 2));

            Assert.Multiple(() => {
                Assert.That(result.RejectedWith,              Is.Null,                                result.Error);
                Assert.That(result.Outcome,                   Is.EqualTo("Answered"),                 result.Error);
                Assert.That(result.Registers,                 Is.EqualTo(new UInt16[] { 0x5375, 0x6E53 }), "not \"SunS\"");
                Assert.That(result.Transport,                 Is.EqualTo("mbaps"));
                Assert.That(result.Connection,                Is.EqualTo("New"));
                Assert.That(result.URL,                       Is.EqualTo($"mbaps://127.0.0.1:{meterB.Port}"));
                Assert.That(result.RequestPDU,                Is.EqualTo("039C400002"));
                Assert.That(result.ResponsePDU,               Is.EqualTo("030453756E53"));
                Assert.That(result.SignedInAs?.Credentials,   Is.EqualTo("Configured"));
                Assert.That(result.SignedInAs?.Method,        Is.EqualTo("Certificate"));
                Assert.That(result.SignedInAs?.Role,          Is.EqualTo(SunSpecRoles.ReadOnly));
                Assert.That(result.Meter?.Accepted,           Is.True);
                Assert.That(result.Meter?.TLSVersion,         Does.StartWith("TLSv1."));
                Assert.That(result.Runtime,                   Is.Not.Null);
            });

        }

        /// <summary>
        /// A named identity whose role may not write is shown as it is, and the
        /// meter refuses the write with an exception: the station does not
        /// stand in the way outside a transaction.
        /// </summary>
        [Test]
        public async Task QueryModbus_AWriteAsANamedReadOnlyIdentity_IsRefusedByTheMeter()
        {

            var (readOnly, _) = await TheMeterOfEVSE2IsRead();

            var result = await Station.QueryModbusAsync(Query(2, 6, MeterModeRegister, Values: [ 0 ], Identity: readOnly));

            Assert.Multiple(() => {
                Assert.That(result.Outcome,                   Is.EqualTo("Exception"),                result.Error);
                Assert.That(result.ExceptionCode,             Is.Not.Null);
                Assert.That(result.SignedInAs?.Credentials,   Is.EqualTo("Named"));
                Assert.That(result.SignedInAs?.Identity,      Is.EqualTo(readOnly));
                Assert.That(result.SignedInAs?.Role,          Is.EqualTo(SunSpecRoles.ReadOnly));
                Assert.That(meterB.Device.Mode,               Is.EqualTo(SunSpecMeterMode.ImportOnly), "a role that may not write wrote");
            });

        }

        /// <summary>
        /// A certificate nobody issued and no certificate at all: the meter
        /// refuses both, and the station says it was refused.
        /// </summary>
        [TestCase(ModbusQueryCredentials.Ephemeral, "Certificate")]
        [TestCase(ModbusQueryCredentials.None,      "None")]
        public async Task QueryModbus_WithCredentialsTheMeterDoesNotKnow_IsRefused(ModbusQueryCredentials Credentials, String Method)
        {

            await TheMeterOfEVSE2IsRead();

            var result = await Station.QueryModbusAsync(Query(2, 3, 40000, Count: 2, Credentials: Credentials));

            Assert.Multiple(() => {
                Assert.That(result.RejectedWith,              Is.Null,                                result.Error);
                Assert.That(result.Outcome,                   Is.AnyOf("Refused", "Failed"),          result.Error);
                Assert.That(result.Registers,                 Is.Null,                                "a meter answered whom it does not know");
                Assert.That(result.SignedInAs?.Credentials,   Is.EqualTo(Credentials.ToString()));
                Assert.That(result.SignedInAs?.Method,        Is.EqualTo(Method));
                Assert.That(result.SignedInAs?.Identity,      Is.Null);
            });

        }

        #endregion

        #region Nothing sent

        [Test]
        public async Task QueryModbus_WhatCannotBeSent_IsRejectedWithItsReason()
        {

            var (readOnly, _) = await TheMeterOfEVSE2IsRead();

            async Task<String?> Reason(ModbusQuery Query)
                => (await Station.QueryModbusAsync(Query)).RejectedWith;

            Assert.That(Station.Certificates.SetActive(readOnly, false, out _, out var error), Is.True, error);

            var cases = new (ModbusQuery Query, String Expected)[] {
                (Query(9, 3, 40000, Count: 2), ModbusQueryRefusals.UnknownEVSE),
                (Query(1, 3, 40000, Count: 2), ModbusQueryRefusals.NoMeter),
                (Query(2, 5, 40000, Values: [ 1 ]), ModbusQueryRefusals.UnsupportedFunction),
                (Query(2, 3, 40000, Count: 0), ModbusQueryRefusals.InvalidRequest),
                (Query(2, 3, 65535, Count: 2), ModbusQueryRefusals.InvalidRequest),
                (Query(2, 6, 40000, Values: [ 1, 2 ]), ModbusQueryRefusals.InvalidRequest),
                (Query(2, 16, 40000, Count: 3, Values: [ 1, 2 ]), ModbusQueryRefusals.InvalidRequest),
                (Query(2, 3, 40000, Count: 2, Unit: 256), ModbusQueryRefusals.InvalidRequest),
                (Query(2, 3, 40000, Count: 2, Timeout: TimeSpan.FromSeconds(61)), ModbusQueryRefusals.InvalidRequest),
                (Query(2, 3, 40000, Count: 2, Identity: "x", Credentials: ModbusQueryCredentials.None), ModbusQueryRefusals.InvalidRequest),
                (Query(2, 3, 40000, Count: 2, Identity: "no-such-identity"), ModbusQueryRefusals.UnknownIdentity),
                (Query(2, 3, 40000, Count: 2, Identity: readOnly), ModbusQueryRefusals.IdentityDisabled)
            };

            var reasons = new List<String?>();

            foreach (var (query, _) in cases)
                reasons.Add(await Reason(query));

            Assert.That(reasons, Is.EqualTo(cases.Select(@case => @case.Expected)));

        }

        /// <summary>
        /// Over a WebSocket no TLS identity is shown, and a connection that is
        /// not up is not one a query goes over - a connection of its own is
        /// tried, and said to be unreachable.
        /// </summary>
        [Test]
        public async Task QueryModbus_OverAWebSocketNobodyAnswers_IsNotApplicableNotConnectedOrUnreachable()
        {

            var readOnly = ImportIdentity(SunSpecRoles.ReadOnly);

            AllAccepted(await SetMeterVariables(1, ("URL", NobodyOverWS), ("Login", "station01"), ("Password", "a-password-of-the-meter")));

            var named     = await Station.QueryModbusAsync(Query(1, 3, 40000, Count: 2, Identity: readOnly));
            var existing  = await Station.QueryModbusAsync(Query(1, 3, 40000, Count: 2));
            var ownOne    = await Station.QueryModbusAsync(Query(1, 3, 40000, Count: 2, NewConnection: true, Timeout: TimeSpan.FromSeconds(2)));

            Assert.Multiple(() => {
                Assert.That(named.RejectedWith,               Is.EqualTo(ModbusQueryRefusals.NotApplicable),  named.Error);
                Assert.That(existing.RejectedWith,            Is.EqualTo(ModbusQueryRefusals.NotConnected),   existing.Error);
                Assert.That(ownOne.RejectedWith,              Is.Null,                                        ownOne.Error);
                Assert.That(ownOne.Outcome,                   Is.AnyOf("Unreachable", "TimedOut"),            ownOne.Error);
                Assert.That(ownOne.Connection,                Is.EqualTo("New"));
                Assert.That(ownOne.Transport,                 Is.EqualTo("ws"));
                Assert.That(ownOne.SignedInAs?.Login,         Is.EqualTo("station01"));
                Assert.That(ownOne.URL,                       Does.Not.Contain("a-password-of-the-meter"));
            });

        }

        #endregion

        #region During a transaction

        /// <summary>
        /// While a car charges, a write goes to the meter only as a certificate
        /// whose role may write (Achim, 2026-12-06): the configured read-only
        /// write identity and ephemeral credentials are rejected before anything
        /// is sent, a named GridServiceSunSpec identity writes.
        /// </summary>
        [Test]
        public async Task QueryModbus_DuringATransaction_AWriteNeedsARoleThatMayWrite()
        {

            var readOnly    = ImportIdentity(SunSpecRoles.ReadOnly);
            var gridService = ImportIdentity(SunSpecRoles.GridService);
            ImportRoot(ChargingStation.MeterCertificateUsage);

            await ReadTheMeterOf(1, "127.0.0.1", meterA.Port, Identities(readOnly, readOnly));

            await Until(() => Station.MeterOf(1)?.Reading is not null, "the meter was not read: " + MeterOfEVSE(1));

            Assert.That(Station.TryPresentToken("reader", 1, CardOfKnown, out _, out var error), Is.True, error);

            await Until(() => Station.Transactions.RunningAt(1) is not null, "no transaction runs at EVSE 1");

            var configured  = await Station.QueryModbusAsync(Query(1, 6, MeterModeRegister, Values: [ 0 ]));
            var ephemeral   = await Station.QueryModbusAsync(Query(1, 6, MeterModeRegister, Values: [ 0 ], Credentials: ModbusQueryCredentials.Ephemeral));
            var read        = await Station.QueryModbusAsync(Query(1, 3, 40000, Count: 2, Credentials: ModbusQueryCredentials.None));

            Assert.Multiple(() => {
                Assert.That(configured.RejectedWith,  Is.EqualTo(ModbusQueryRefusals.WriteRoleRequired), configured.Error);
                Assert.That(ephemeral.RejectedWith,   Is.EqualTo(ModbusQueryRefusals.WriteRoleRequired), ephemeral.Error);
                Assert.That(read.RejectedWith,        Is.Null,                                           "a read is held to a role during a transaction");
                Assert.That(meterA.Device.Mode,       Is.EqualTo(SunSpecMeterMode.ImportOnly));
            });

            try
            {

                var written = await Station.QueryModbusAsync(Query(1, 6, MeterModeRegister, Values: [ 0 ], Identity: gridService));

                Assert.That(written.Outcome,     Is.EqualTo("Answered"), written.Error);
                Assert.That(meterA.Device.Mode,  Is.EqualTo(SunSpecMeterMode.Net), "the meter was not written");

            }
            finally
            {
                await Station.QueryModbusAsync(Query(1, 6, MeterModeRegister, Values: [ (Int32) SunSpecMeterMode.ImportOnly ], Identity: gridService));
            }

        }

        #endregion

        #region Over OCPP

        /// <summary>
        /// A CSMS's QueryModbus reaches the station's meter through the bridge,
        /// and comes back with what the meter said - in OCPP 2.1 as the page
        /// and the command line get it.
        /// </summary>
        [Test]
        public async Task QueryModbus_OverOCPP_ReachesTheMeterOfTheStation()
        {

            await TheMeterOfEVSE2IsRead();

            var response = await Station.DeviceModelBridge.QueryModbus(
                               new protocols.OCPPv2_1.CSMS.QueryModbusRequest(
                                   protocols.WWCP.NetworkingNode.SourceRouting.To(protocols.WWCP.NetworkingNode.NetworkingNode_Id.Parse("cs1")),
                                   2,
                                   3,
                                   40000,
                                   2,
                                   null,
                                   null,
                                   null,
                                   "Configured",
                                   null,
                                   null,
                                   NetworkPath: protocols.WWCP.NetworkingNode.NetworkPath.From(protocols.WWCP.NetworkingNode.NetworkingNode_Id.Parse("CSMS1"))
                               )
                           );

            Assert.Multiple(() => {
                Assert.That(response.Status,                  Is.EqualTo(protocols.OCPPv2_1.GenericStatus.Accepted),  response.Error);
                Assert.That(response.Outcome,                 Is.EqualTo("Answered"),                                  response.Error);
                Assert.That(response.Registers,               Is.EqualTo(new UInt16[] { 0x5375, 0x6E53 }));
                Assert.That(response.EVSE,                    Is.EqualTo(2));
                Assert.That(response.Transport,               Is.EqualTo("mbaps"));
                Assert.That(response.SignedInAs?.Role, Is.EqualTo(SunSpecRoles.ReadOnly));
            });

        }

        #endregion

        #region The web interface and the command line

        /// <summary>
        /// The Meters page's request with a QueryModbus word is a QueryModbus,
        /// answered as OCPP answers it; a write still asks the permission that
        /// runs the meters.
        /// </summary>
        [Test]
        public async Task QueryModbus_OverTheHTTPAPI_IsAnsweredAsOCPPAnswersIt()
        {

            await TheMeterOfEVSE2IsRead();

            using var http = await SignedIn();

            using (var response = await http.PostAsync("api/v1/meters/modbus", JSONBody(new JProperty("evse", 2), new JProperty("function", 3), new JProperty("address", 40000), new JProperty("count", 2),
                                                                                        new JProperty("credentials", "Configured"))))
            {
                var json = JObject.Parse(await response.Content.ReadAsStringAsync());
                Assert.That(response.StatusCode,                               Is.EqualTo(System.Net.HttpStatusCode.OK), json.ToString());
                Assert.That(json.Value<String>("status"),                      Is.EqualTo("Accepted"));
                Assert.That(json.Value<String>("outcome"),                     Is.EqualTo("Answered"));
                Assert.That(json["registers"]!.Values<Int32>(),                Is.EqualTo(new[] { 0x5375, 0x6E53 }));
                Assert.That(json["signedInAs"]!.Value<String>("role"),         Is.EqualTo(SunSpecRoles.ReadOnly));
                Assert.That(json.Value<Int64?>("runtime"),                     Is.Not.Null);
            }

            using (var response = await http.PostAsync("api/v1/meters/modbus", JSONBody(new JProperty("evse", 1), new JProperty("function", 3), new JProperty("address", 40000), new JProperty("count", 2),
                                                                                        new JProperty("unit", 1))))
            {
                var json = JObject.Parse(await response.Content.ReadAsStringAsync());
                Assert.That(response.StatusCode,                               Is.EqualTo(System.Net.HttpStatusCode.NotFound), json.ToString());
                Assert.That(json.Value<String>("status"),                      Is.EqualTo("Rejected"));
                Assert.That(json.Value<String>("reasonCode"),                  Is.EqualTo(ModbusQueryRefusals.NoMeter));
            }

            using (var response = await http.PostAsync("api/v1/meters/modbus", JSONBody(new JProperty("evse", 2), new JProperty("function", 3), new JProperty("address", 40000), new JProperty("count", 2),
                                                                                        new JProperty("credentials", "Sometimes"))))
                Assert.That(response.StatusCode,                               Is.EqualTo(System.Net.HttpStatusCode.BadRequest));

            await Become("cpo", "systemadmin");

            using (var response = await http.PostAsync("api/v1/meters/modbus", JSONBody(new JProperty("evse", 2), new JProperty("function", 6), new JProperty("address", MeterModeRegister), new JProperty("value", 1),
                                                                                        new JProperty("credentials", "None"))))
                Assert.That(response.StatusCode,                               Is.EqualTo(System.Net.HttpStatusCode.Forbidden), "the operator may write to a meter");


        }

        [Test]
        public async Task QueryModbus_AtTheCommandLine_SaysWhatCameBack()
        {

            await TheMeterOfEVSE2IsRead();

            var said = await new QueryModbusCommand(new StationCLI(Station)).
                                 Execute([ QueryModbusCommand.CommandName, "2", "3", "40000", "2", "timeout", "5" ], CancellationToken.None);

            Assert.That(said[0],                  Does.StartWith("Answered after "),  String.Join("\n", said));
            Assert.That(String.Join("\n", said),  Does.Contain("0x5375").And.Contain("0x6E53").And.Contain(SunSpecRoles.ReadOnly));

            Assert.That(QueryModbusCommand.TryParse([ QueryModbusCommand.CommandName, "2", "16", "40000", "1", "2", "as", "id1", "new", "unit", "7" ], "cli:test", out var query, out var error), Is.True, error);

            Assert.Multiple(() => {
                Assert.That(query!.Values,          Is.EqualTo(new Int64[] { 1, 2 }));
                Assert.That(query.Count,            Is.Null);
                Assert.That(query.Identity,         Is.EqualTo("id1"));
                Assert.That(query.NewConnection,    Is.True);
                Assert.That(query.Unit,             Is.EqualTo(7));
            });

            Assert.That(QueryModbusCommand.TryParse([ QueryModbusCommand.CommandName, "2", "3", "40000", "2", "3" ], "cli:test", out _, out _), Is.False, "a read took two counts");

            var rejected = await new QueryModbusCommand(new StationCLI(Station)).
                                     Execute([ QueryModbusCommand.CommandName, "1", "3", "40000", "2" ], CancellationToken.None);

            Assert.That(rejected[0], Does.StartWith($"Rejected: {ModbusQueryRefusals.NoMeter}"));

        }

        #endregion

    }

}
