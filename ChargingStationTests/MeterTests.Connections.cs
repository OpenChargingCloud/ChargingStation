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

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.WWCP.Node.Connections;

using OCPPv2_1   = cloud.charging.open.protocols.OCPPv2_1;
using URL        = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;
using I18NString = org.GraphDefined.Vanaheimr.Illias.I18NString;
using User_Id    = org.GraphDefined.Vanaheimr.Illias.User_Id;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The connection a meter is read over - ws://, wss:// or ssh:// - as a
    /// CSMS configures it through ModbusTLSClientController of the meter's
    /// EVSE (white paper "Secure Modbus", section 9.8, G8).
    /// </summary>
    public partial class MeterTests
    {

        #region (helpers) MeterConnection(URL) / CredentialsOf(Connection) / ReadResult(EVSE, Variable)

        /// <summary>
        /// Nothing listens on the discard port, so a connection made there by
        /// itself is tried, and never up.
        /// </summary>
        private const String  NobodyOverWS   = "ws://127.0.0.1:9/modbus";
        private const String  NobodyOverWSS  = "wss://127.0.0.1:9/modbus";
        private const String  NobodyOverSSH  = "ssh://meter@127.0.0.1:9";

        private const String  HostKeyA       = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

        private ConnectionEntry? MeterConnection(String URL)

            => Station.Connections.Connections.SingleOrDefault(connection => connection.ConnectionType == ConnectionType.EnergyMeter &&
                                                                             connection.URL.ToString()   == org.GraphDefined.Vanaheimr.Hermod.HTTP.URL.Parse(URL).ToString());

        private AuthenticationEntry? CredentialsOf(ConnectionEntry? Connection)

            => Station.Connections.Authentications.SingleOrDefault(entry => entry.Id == Connection?.AuthenticationId);

        private OCPPv2_1.GetVariableResult ReadResult(Byte    EVSE,
                                                      String  Variable)
        {

            var node = Station.OCPPv2_1Node;

            return OCPPv2_1.DeviceModel.GetVariables([ new OCPPv2_1.GetVariableData(new OCPPv2_1.Component(nameof(OCPPv2_1.ModbusTLSClientController), EVSE.ToString()),
                                                                                    new OCPPv2_1.Variable(Variable)) ],
                                                     (name, evse) => node.GetComponentConfigs(name, evse)).Single();

        }

        private static void AllAccepted(OCPPv2_1.SetVariableResult[] Results)

            => Assert.That(Results.Select(result => result.AttributeStatus), Is.All.EqualTo(OCPPv2_1.SetVariableStatus.Accepted), Said(Results));

        private static void AllRejected(OCPPv2_1.SetVariableResult[] Results, String Why)
        {
            Assert.That(Results.Select(result => result.AttributeStatus),                   Is.All.EqualTo(OCPPv2_1.SetVariableStatus.Rejected), Said(Results));
            Assert.That(Results.Select(result => result.AttributeStatusInfo?.AdditionalInfo), Has.Some.Contain(Why),                          Said(Results));
        }

        #endregion


        #region AURLNoConnectionGoesTo_MakesOne_WithWhatTheRequestSays()

        /// <summary>
        /// A ws:// URL no connection goes to makes one of the type EnergyMeter,
        /// switched on, signing in with the login and the password of the same
        /// request; the login is read back, the password is not, and the
        /// connection is said to be down.
        /// </summary>
        [Test]
        public async Task AURLNoConnectionGoesTo_MakesOne_WithWhatTheRequestSays()
        {

            var results     = await SetMeterVariables(1, ("URL", NobodyOverWS), ("Login", "station01"), ("Password", "a-password-of-the-meter"));

            AllAccepted(results);

            var connection  = MeterConnection(NobodyOverWS);
            var credentials = CredentialsOf(connection);

            Assert.Multiple(() => {
                Assert.That(connection,                                     Is.Not.Null, "no connection was made");
                Assert.That(connection?.AutoConnect,                        Is.True,     "the connection made is not switched on");
                Assert.That(credentials?.Kind,                              Is.EqualTo(AuthenticationKind.Basic));
                Assert.That(credentials?.Login?.ToString(),                 Is.EqualTo("station01"));
                Assert.That(credentials?.Password,                          Is.EqualTo("a-password-of-the-meter"));
                Assert.That(EntryInTheFile(1)?.Value<String>("url"),        Is.EqualTo(NobodyOverWS));
                Assert.That(MeterVariable(1, "Login"),                      Is.EqualTo("station01"));
                Assert.That(ReadResult(1, "Password").AttributeStatus,      Is.EqualTo(OCPPv2_1.GetVariableStatus.Rejected), "the password was read back");
                Assert.That(ReadResult(1, "TOTPSecret").AttributeStatus,    Is.EqualTo(OCPPv2_1.GetVariableStatus.Rejected), "the secret was read back");
                Assert.That(MeterVariable(1, "ConnectionStatus"),           Is.Empty,    "a connection nothing answers is said to be up");
            });

        }

        #endregion

        #region APasswordAndATOTPSecret_InOneRequest_AreRefused()

        /// <summary>
        /// The credentials are a password or a TOTP secret, never both: a
        /// request that sets both is refused, and nothing is made.
        /// </summary>
        [Test]
        public async Task APasswordAndATOTPSecret_InOneRequest_AreRefused()
        {

            var results = await SetMeterVariables(1, ("URL", NobodyOverWS), ("Login", "station01"), ("Password", "a-password-of-the-meter"), ("TOTPSecret", "a-secret-of-the-meter"));

            AllRejected(results, "TOTP");

            Assert.Multiple(() => {
                Assert.That(MeterConnection(NobodyOverWS),  Is.Null, "a connection was made");
                Assert.That(EntryInTheFile(1),              Is.Null, "the meter was written down");
            });

        }

        #endregion

        #region ATOTPSecret_TurnsThePasswordIntoOne_AndEmptyTakesTheCredentialsAway()

        /// <summary>
        /// A TOTP secret makes the credentials TOTP, for the same login; an
        /// empty one takes them away, and the entry the meter had of its own
        /// goes with them.
        /// </summary>
        [Test]
        public async Task ATOTPSecret_TurnsThePasswordIntoOne_AndEmptyTakesTheCredentialsAway()
        {

            AllAccepted(await SetMeterVariables(1, ("URL", NobodyOverWS), ("Login", "station01"), ("Password", "a-password-of-the-meter")));

            var first = MeterConnection(NobodyOverWS)!.AuthenticationId;

            AllAccepted(await SetMeterVariables(1, ("TOTPSecret", "a-secret-of-the-meter-1234")));

            var credentials = CredentialsOf(MeterConnection(NobodyOverWS));

            Assert.Multiple(() => {
                Assert.That(credentials?.Kind,              Is.EqualTo(AuthenticationKind.TOTP));
                Assert.That(credentials?.Login?.ToString(), Is.EqualTo("station01"));
                Assert.That(credentials?.SharedSecret,      Is.EqualTo("a-secret-of-the-meter-1234"));
            });

            AllAccepted(await SetMeterVariables(1, ("TOTPSecret", "")));

            Assert.Multiple(() => {
                Assert.That(MeterConnection(NobodyOverWS)!.AuthenticationId,                     Is.Null,  "the credentials were not taken away");
                Assert.That(Station.Connections.Authentications.Select(entry => entry.Id),       Has.None.EqualTo(first), "the meter's own credentials stayed behind");
                Assert.That(Station.Connections.Authentications.Select(entry => entry.Id),       Has.None.EqualTo(credentials?.Id), "the meter's own credentials stayed behind");
                Assert.That(MeterVariable(1, "Login"),                                           Is.Empty);
            });

        }

        #endregion

        #region SharedCredentials_AreNotChanged_TheMeterGetsItsOwn()

        /// <summary>
        /// Credentials another connection signs in with as well are not changed
        /// for a meter: its connection gets its own.
        /// </summary>
        [Test]
        public async Task SharedCredentials_AreNotChanged_TheMeterGetsItsOwn()
        {

            Assert.That(Station.Connections.TryAddPasswordAuthentication(User_Id.Parse("shared"), "a-shared-password", I18NString.Create("Shared"), out var shared, out var error),
                        Is.True, error);

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create("The meter"),        URL.Parse(NobodyOverWS),                "EnergyMeter", false, shared, null, out _, out error), Is.True, error);
            Assert.That(Station.Connections.TryAddConnection(I18NString.Create("Something else"),   URL.Parse("ws://127.0.0.1:9/elsewhere"), "EnergyMeter", false, shared, null, out _, out error), Is.True, error);

            AllAccepted(await SetMeterVariables(1, ("URL", NobodyOverWS), ("Password", "the-meters-own-password")));

            var ownNow = CredentialsOf(MeterConnection(NobodyOverWS));
            var other  = Station.Connections.Authentications.Single(entry => entry.Id == shared);

            Assert.Multiple(() => {
                Assert.That(ownNow?.Id,                 Is.Not.EqualTo(shared),               "the shared credentials were changed");
                Assert.That(ownNow?.Login?.ToString(),  Is.EqualTo("shared"),                 "the login was not kept");
                Assert.That(ownNow?.Password,           Is.EqualTo("the-meters-own-password"));
                Assert.That(other.Password,             Is.EqualTo("a-shared-password"),      "the shared password was changed");
            });

        }

        #endregion

        #region AClientIdentity_IsShownOverWSS_AndOnlyThere()

        /// <summary>
        /// A client identity is shown over wss://, and not together with a
        /// password; over ws:// there is no TLS handshake to show one in.
        /// </summary>
        [Test]
        public async Task AClientIdentity_IsShownOverWSS_AndOnlyThere()
        {

            var identity = ImportIdentity(SunSpecRoles.ReadOnly);

            AllAccepted(await SetMeterVariables(1, ("URL", NobodyOverWSS), ("ClientIdentity", identity)));

            Assert.Multiple(() => {
                Assert.That(MeterConnection(NobodyOverWSS)?.CertificateId,  Is.EqualTo(identity));
                Assert.That(MeterVariable(1, "ClientIdentity"),             Is.EqualTo(identity));
            });

            AllRejected(await SetMeterVariables(1, ("Login", "station01"), ("Password", "a-password-of-the-meter")), "one way");

            AllRejected(await SetMeterVariables(2, ("URL", NobodyOverWS), ("ClientIdentity", identity)), "TLS");

            Assert.That(MeterConnection(NobodyOverWS), Is.Null, "a connection was made for what was refused");

        }

        #endregion

        #region AMeterOverSSH_IsHeldToItsHostKeys_AndAHostKeyAskedAbout_IsConfirmedByPinningIt()

        /// <summary>
        /// Over ssh:// the host keys and the trust on first use are the
        /// connection's; the station's own key is shown to be entered at the
        /// meter; a host key written down under Ask is confirmed by writing it
        /// into the pins. Over ws:// there is no host key, and over SSH the
        /// login is the URL's.
        /// </summary>
        [Test]
        public async Task AMeterOverSSH_IsHeldToItsHostKeys_AndAHostKeyAskedAbout_IsConfirmedByPinningIt()
        {

            AllAccepted(await SetMeterVariables(1, ("URL", NobodyOverSSH), ("SSHTrustOnFirstUse", "Ask"), ("SSHOnPinMismatch", "Record"), ("SSHProbationTime", "120")));

            var connection = MeterConnection(NobodyOverSSH)!;

            Assert.Multiple(() => {
                Assert.That(connection.SshTrustOnFirstUse,            Is.EqualTo(SshTrustOnFirstUse.Ask));
                Assert.That(connection.SshOnPinMismatch,              Is.EqualTo(SshOnPinMismatch.Record));
                Assert.That(connection.SshProbationTime,              Is.EqualTo(TimeSpan.FromSeconds(120)));
                Assert.That(MeterVariable(1, "SSHTrustOnFirstUse"),   Is.EqualTo("Ask"));
                Assert.That(MeterVariable(1, "SSHOnPinMismatch"),     Is.EqualTo("Record"));
                Assert.That(MeterVariable(1, "SSHProbationTime"),     Is.EqualTo("120"));
                Assert.That(MeterVariable(1, "Login"),                Is.EqualTo("meter"));
                Assert.That(MeterVariable(1, "SSHClientPublicKey"),   Does.StartWith("ssh-"));
                Assert.That(MeterVariable(1, "SSHHostKeyAwaiting"),   Is.Empty);
            });

            Assert.That(Station.Connections.TryAwaitHostKey(connection.Id, connection.URL, HostKeyA, out var error), Is.True, error);

            Assert.That(MeterVariable(1, "SSHHostKeyAwaiting"), Is.EqualTo(HostKeyA));

            AllAccepted(await SetMeterVariables(1, ("SSHHostKeyPins", HostKeyA)));

            Assert.Multiple(() => {
                Assert.That(MeterConnection(NobodyOverSSH)!.SshHostKey,  Is.EqualTo(HostKeyA));
                Assert.That(MeterVariable(1, "SSHHostKeyPins"),          Is.EqualTo(HostKeyA));
                Assert.That(MeterVariable(1, "SSHHostKeyAwaiting"),      Is.Empty, "the host key confirmed still waits");
            });

            AllRejected(await SetMeterVariables(1, ("Login", "somebody")),                             "URL");
            AllRejected(await SetMeterVariables(2, ("URL", NobodyOverWS), ("SSHHostKeyPins", HostKeyA)), "SSH");

        }

        #endregion

        #region TwoEVSEs_ReadOverOneConnection_ShareIt()

        /// <summary>
        /// Two EVSEs whose meters are read at one URL are read over one
        /// connection: what is changed through either is changed for both.
        /// </summary>
        [Test]
        public async Task TwoEVSEs_ReadOverOneConnection_ShareIt()
        {

            AllAccepted(await SetMeterVariables(1, ("URL", NobodyOverWS), ("Login", "station01"), ("Password", "a-password-of-the-meter")));
            AllAccepted(await SetMeterVariables(2, ("URL", NobodyOverWS), ("Unit", "2")));
            AllAccepted(await SetMeterVariables(2, ("Login", "station02"), ("Password", "another-password-of-it")));

            Assert.Multiple(() => {
                Assert.That(Station.Connections.Connections.Count(connection => connection.URL.ToString() == NobodyOverWS),  Is.EqualTo(1));
                Assert.That(MeterVariable(1, "Login"),                                                                        Is.EqualTo("station02"));
                Assert.That(CredentialsOf(MeterConnection(NobodyOverWS))?.Password,                                           Is.EqualTo("another-password-of-it"));
            });

        }

        #endregion

        #region AConnectionNoMeterNames_IsSwitchedOff_NotDeleted()

        /// <summary>
        /// A connection no meter is read over any more is switched off and
        /// kept; while another EVSE's meter is read over it, it stays on.
        /// </summary>
        [Test]
        public async Task AConnectionNoMeterNames_IsSwitchedOff_NotDeleted()
        {

            AllAccepted(await SetMeterVariables(1, ("URL", NobodyOverWS)));
            AllAccepted(await SetMeterVariables(2, ("URL", NobodyOverWS)));

            AllAccepted(await SetMeterVariables(1, ("URL", "")));

            Assert.That(MeterConnection(NobodyOverWS)?.AutoConnect, Is.True, "a connection another meter is read over was switched off");

            AllAccepted(await SetMeterVariables(2, ("URL", NobodyOverWSS)));

            Assert.Multiple(() => {
                Assert.That(MeterConnection(NobodyOverWS),               Is.Not.Null, "the connection was deleted");
                Assert.That(MeterConnection(NobodyOverWS)?.AutoConnect,  Is.False,    "the connection no meter names is still switched on");
                Assert.That(MeterConnection(NobodyOverWSS)?.AutoConnect, Is.True);
            });

            AllAccepted(await SetMeterVariables(1, ("URL", NobodyOverWS)));

            Assert.That(MeterConnection(NobodyOverWS)?.AutoConnect, Is.True, "the connection a meter is read over again stays off");

        }

        #endregion

    }

}
