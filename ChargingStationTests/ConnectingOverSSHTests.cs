/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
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
using System.Security.Cryptography;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Server;
using org.GraphDefined.Vanaheimr.Norn.NTS;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP;
using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.OCPPv2_1;
using cloud.charging.open.protocols.OCPPv2_1.CSMS;

using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.OCPP.Node;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.protocols.WWCP.Node.KeyPins;
using cloud.charging.open.protocols.WWCP.Node.SecureShell;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A charging station that connects to its CSMS over SSH: signed in with its
    /// own key, the server believed by its host key, and OCPP spoken over the
    /// subsystem "ocpp@open.charging.cloud".
    /// </summary>
    /// <remarks>
    /// An SSH server of the test's own stands in for the CSMS, with the
    /// message subsystem the OCPP nodes speak and the least of a CSMS behind
    /// it: it answers a BootNotification with Accepted, a Heartbeat with its
    /// time, and every other request with an empty answer, and it keeps who
    /// signed in, with which key, and what it was sent.
    /// </remarks>
    [TestFixture]
    public partial class ConnectingOverSSHTests
    {

        #region (class) SshCSMS

        /// <summary>
        /// A CSMS of the least kind, over SSH.
        /// </summary>
        private sealed class SshCSMS : IAsyncDisposable
        {

            private readonly ConcurrentQueue<JArray>                      received   = new ();
            private readonly ConcurrentQueue<(User_Id User, Byte[] Key)> logins     = new ();

            public ISshHostKey       HostKey        { get; }
            public SshServer         Server         { get; }
            public SshMessageServer  Messages       { get; }

            /// <summary>
            /// Whether it lets in whoever shows a key.
            /// </summary>
            public Boolean           LetsIn         { get; set; } = true;

            /// <summary>
            /// The one key it lets in, where it is not whoever shows one: a
            /// server whose authorized_keys has one line.
            /// </summary>
            public Byte[]?           LetsInOnly     { get; set; }

            /// <summary>
            /// The login and password it lets in beside the keys - or none,
            /// as a server that takes no passwords.
            /// </summary>
            public (String User, String Password)?  TakesPassword  { get; set; }

            /// <summary>
            /// Who tried to sign in with a password, and with which.
            /// </summary>
            public (String User, String Password)[] Passwords
                => [.. passwords];

            private readonly ConcurrentQueue<(String User, String Password)>  passwords  = new ();

            /// <summary>
            /// The login whose one-time password it lets in, with the secret
            /// it is made of - or none.
            /// </summary>
            public (String User, TOTPConfig Config)?  TakesTOTP  { get; set; }

            /// <summary>
            /// How it takes that one-time password: as a "password", as the
            /// answer to a "keyboard-interactive" prompt, or bound to the
            /// session as "totp@open.charging.cloud".
            /// </summary>
            public String  TakesTOTPAs  { get; set; } = UserAuthentication.PasswordMethod;

            /// <summary>
            /// The methods it was signed in with, or tried with, beside keys.
            /// </summary>
            public String[] Methods
                => [.. methods];

            private readonly ConcurrentQueue<String>  methods  = new ();

            private Boolean IsTheOneTimePassword(String User, String Sent, ReadOnlyMemory<Byte> SessionId)
            {

                if (TakesTOTP is not (String user, TOTPConfig config) || user != User)
                    return false;

                if (!SessionId.IsEmpty)
                    return SshSessionBoundTotp.Verify(config, Sent, SessionId.Span);

                var (previous, current, next, _, _) = TOTPGenerator.GenerateTOTPs(config.SharedSecret, config.ValidityTime, config.Length ?? 12,
                                                                                 config.Alphabet, null, null, config.HashAlgorithm);

                return Sent == previous || Sent == current || Sent == next;

            }

            /// <summary>
            /// One prompt, for the one-time password.
            /// </summary>
            private sealed class Prompt(SshCSMS CSMS, String User) : ISshKeyboardInteractiveFactor
            {

                public String                    Name         => "";
                public String                    Instruction  => "";
                public IReadOnlyList<SshPrompt>  Prompts      => [ new SshPrompt("One-time password: ", false) ];

                public ValueTask<Boolean> ValidateAsync(IReadOnlyList<String> Responses, CancellationToken CancellationToken = default)
                {
                    CSMS.methods.Enqueue(UserAuthentication.KeyboardInteractiveMethod);
                    return ValueTask.FromResult(Responses.Count == 1 && CSMS.IsTheOneTimePassword(User, Responses[0], default));
                }

            }

            /// <summary>
            /// Its door: a key as before, and a password where it takes one.
            /// </summary>
            private sealed class Door(SshCSMS CSMS) : ISshUserAuthenticator
            {

                public IReadOnlyList<String> OfferedMethods
                {
                    get
                    {

                        var offered = new List<String> { UserAuthentication.PublicKeyMethod };

                        if (CSMS.TakesTOTP is not null && CSMS.TakesTOTPAs != UserAuthentication.PasswordMethod)
                            offered.Add(CSMS.TakesTOTPAs);

                        if (CSMS.TakesPassword is not null || (CSMS.TakesTOTP is not null && CSMS.TakesTOTPAs == UserAuthentication.PasswordMethod))
                            offered.Add(UserAuthentication.PasswordMethod);

                        return offered;

                    }
                }

                public ValueTask<Boolean> AuthorizePublicKeyAsync(SshPublicKeyAuthRequest Request, CancellationToken CancellationToken = default)
                {
                    CSMS.logins.Enqueue((Request.Username, Request.PublicKeyBlob));
                    return ValueTask.FromResult(CSMS.LetsIn && (CSMS.LetsInOnly is null || CSMS.LetsInOnly.AsSpan().SequenceEqual(Request.PublicKeyBlob)));
                }

                public ValueTask<Boolean> AuthorizePasswordAsync(User_Id Username, String Password, CancellationToken CancellationToken = default)
                {
                    CSMS.passwords.Enqueue((Username.ToString(), Password));
                    CSMS.methods.  Enqueue(UserAuthentication.PasswordMethod);
                    return ValueTask.FromResult((CSMS.TakesPassword is (String, String) taken && taken == (Username.ToString(), Password)) ||
                                                (CSMS.TakesTOTPAs == UserAuthentication.PasswordMethod && CSMS.IsTheOneTimePassword(Username.ToString(), Password, default)));
                }

                public ISshKeyboardInteractiveFactor? GetKeyboardInteractive(User_Id Username)
                    => CSMS.TakesTOTP is not null && CSMS.TakesTOTPAs == UserAuthentication.KeyboardInteractiveMethod
                           ? new Prompt(CSMS, Username.ToString())
                           : null;

                public ValueTask<Boolean> AuthorizeSessionBoundTotpAsync(User_Id Username, String Totp, ReadOnlyMemory<Byte> SessionId, System.Net.IPAddress? Client, CancellationToken CancellationToken = default)
                {
                    CSMS.methods.Enqueue(UserAuthentication.SessionBoundTotpMethod);
                    return ValueTask.FromResult(CSMS.TakesTOTPAs == UserAuthentication.SessionBoundTotpMethod && CSMS.IsTheOneTimePassword(Username.ToString(), Totp, SessionId));
                }

            }

            /// <summary>
            /// Whether it serves OCPP to whoever it let in - or refuses the
            /// subsystem, as a server does whose access rules deny it.
            /// </summary>
            public Boolean           ServesOCPP     { get; set; } = true;

            /// <summary>
            /// An NTS server whose key exchange it serves beside OCPP, as the
            /// subsystem "ntske/1@open.charging.cloud" on the same listener -
            /// section 8.3 of the white paper "NTS Key Establishment over SSH" -
            /// or none.
            /// </summary>
            public NTSServer?        Time           { get; set; }

            /// <summary>
            /// How many HELLOs it was sent so far.
            /// </summary>
            public Int32             Hellos         => hellos;
            private Int32            hellos;

            /// <summary>
            /// Asked of every HELLO, with how many came before it: a refusal, or
            /// null to welcome it.
            /// </summary>
            public Func<Int32, SshHelloVerdict?>?  RefuseHello  { get; set; }

            public IPPort            Port
                => Server.LocalEndPoint.Port;

            public String            Fingerprint
                => SshFingerprint.Sha256(HostKey.PublicKeyBlob);

            public SshCSMS(ISshHostKey? Key = null)
            {

                this.HostKey = Key ?? SshHostKey.GenerateEd25519();

                Messages  = new SshMessageServer(new SshMessageServerOptions {
                                Subsystem     = "ocpp@open.charging.cloud",
                                Subprotocols  = [ "ocpp2.1", "ocpp2.0.1", "ocpp1.6" ]
                            });

                Messages.ValidateHello = (server, context, hello, subprotocol, cancellationToken) => {
                                             var before = Interlocked.Increment(ref hellos) - 1;
                                             return ValueTask.FromResult(RefuseHello?.Invoke(before) ?? SshHelloVerdict.Accept());
                                         };

                Messages.OnTextMessageReceived += async (timestamp, sender, connection, text, cancellationToken) => {

                    var message = JArray.Parse(text);

                    received.Enqueue(message);

                    if (message[0].Value<Int32>() != 2)
                        return;

                    var action  = message[2].Value<String>();

                    var answer  = new JArray(3, message[1], action switch {

                                      "BootNotification"  => new JObject(
                                                                 new JProperty("status",       "Accepted"),
                                                                 new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o")),
                                                                 new JProperty("interval",     300)
                                                             ),

                                      "Heartbeat"         => new JObject(
                                                                 new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o"))
                                                             ),

                                      "SignSSHKey"        => new JObject(
                                                                 new JProperty("status",       "Accepted")
                                                             ),

                                      _                   => new JObject()

                                  });

                    await connection.SendTextMessage(answer.ToString(Formatting.None), cancellationToken);

                };

                Server    = new SshServer(new SshServerOptions {
                                HostKeys       = [ HostKey ],
                                Authenticator  = new Door(this),
                                Subsystems     = (session, name, cancellationToken) =>
                                                     ValueTask.FromResult(name == Messages.Subsystem
                                                                              ? ServesOCPP ? Messages.Handler : null
                                                                              : name == NTSKE_SSH.SubsystemName && Time is NTSServer time
                                                                                    ? time.ServeSSHSubsystemAsync
                                                                                    : null)
                            });

            }

            public Task Start()
                => Server.StartAsync(new IPSocket(IPv4Address.Localhost, IPPort.Auto), CancellationToken.None).AsTask();

            /// <summary>
            /// The requests of the given action it was sent so far.
            /// </summary>
            public JArray[] Requests(String Action)
                => [.. received.Where(message => message[0].Value<Int32>() == 2 &&
                                                 message[2].Value<String>() == Action)];

            /// <summary>
            /// Who tried to sign in, with which key.
            /// </summary>
            public (User_Id User, Byte[] Key)[] Logins
                => [.. logins];

            /// <summary>
            /// Ask the station something over its connection, and wait for the
            /// answer: a CALLRESULT or a CALLERROR.
            /// </summary>
            /// <param name="Id">The message id, for a request signed for it; a new one otherwise.</param>
            public async Task<JArray> Ask(String Action, JObject Payload, String? Id = null)
            {

                // The station is connected with the WELCOME, which this server sends before it
                // has the connection on its books.
                await Until(() => Messages.Connections.Any(), "The CSMS having the connection on its books");

                var id          = Id ?? Guid.NewGuid().ToString();
                var connection  = Messages.Connections.First();

                await connection.SendTextMessage(new JArray(2, id, Action, Payload).ToString(Formatting.None));

                var until       = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);

                while (DateTimeOffset.UtcNow < until)
                {
                    if (received.FirstOrDefault(message => message[0].Value<Int32>() is 3 or 4 && message[1].Value<String>() == id) is JArray answer)
                        return answer;
                    await Task.Delay(20);
                }

                throw new TimeoutException($"The station did not answer '{Action}' within 10 s.");

            }

            /// <summary>
            /// Ask the station a request under the message id it was signed for:
            /// a signature names the message id, so the same payload under another
            /// one is not signed at all.
            /// </summary>
            public Task<JArray> Ask(String Action, (JObject Payload, String Id) Message)
                => Ask(Action, Message.Payload, Message.Id);

            public ValueTask DisposeAsync()
                => Server.DisposeAsync();

        }

        #endregion

        #region Data

        private String            directory  = "";
        private ChargingStation?  station;
        private SshCSMS?          csms;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task MakeAStationAndACSMS()
        {

            directory  = TestStations.TemporaryDirectory("connecting-ssh");
            station    = TestStations.New(directory, TestStations.Offline);

            csms       = new SshCSMS();
            await csms.Start();

        }

        [TearDown]
        public async Task TakeThemAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            if (csms is not null)
                await csms.DisposeAsync();

            station  = null;
            csms     = null;

            TestStations.Remove(directory);

        }

        #endregion

        #region (private) Helpers

        private String SshURL(String Login = "cs001")
            => $"ssh://{Login}@127.0.0.1:{csms!.Port}";

        private async Task Start()
            => station = await TestStations.Booted(station!, directory);

        private static IPPort FreeUDPPort()
        {
            using var udp = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            return IPPort.Parse((UInt16) ((System.Net.IPEndPoint) udp.Client.LocalEndPoint!).Port);
        }

        private static async Task Until(Func<Boolean> Condition, String What, Func<String>? Otherwise = null)
        {
            var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
            while (!Condition())
            {
                if (DateTimeOffset.UtcNow > until)
                    Assert.Fail($"{What} did not happen within 15 s.{(Otherwise is not null ? " " + Otherwise() : "")}");
                await Task.Delay(20);
            }
        }

        private String SaidOf(String Id)
            => station!.OutboundConnections.TryGetValue(Id, out var said) ? said : "nothing yet";

        /// <summary>
        /// Make the station's name servers know the given name as 127.0.0.1 -
        /// a name of .test, which no name server on the Internet knows (RFC
        /// 6761 §6.2): it reaches the test's CSMS only through them. Not one of
        /// .invalid: that has no address, and a DNS client is not even asked
        /// for one (RFC 6761 §6.4).
        /// </summary>
        private void TheStationsNameServersKnow(String Name)
        {

            var name = DomainName.Parse(Name);

            station!.DNSClient.DNSCache.Add      (DNSServiceName.Parse(Name), new A(name, DNSQueryClasses.IN, TimeSpan.FromHours(1), IPv4Address.Localhost));
            station. DNSClient.DNSCache.AddNoData(DNSServiceName.Parse(Name), DNSResourceRecordTypes.AAAA, TimeSpan.FromHours(1));

        }

        #endregion


        #region AStationRegistersOverSSHWithItsOwnKeyAndLearnsTheHostKeyOnProbation()

        /// <summary>
        /// Connected over SSH, a station signs in as the URL says with a key of
        /// its own, registers with its CSMS, and - where it trusts on first use
        /// and pins nothing - learns the host key it was shown, on probation:
        /// until a signed pin set confirms it, it executes nothing its server
        /// asks but such a pin set.
        /// </summary>
        [Test]
        public async Task AStationRegistersOverSSHWithItsOwnKeyAndLearnsTheHostKeyOnProbation()
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error,
                                                              SshTrust: new SshTrustSettings("HostKey", null, null)),
                        Is.True, error);

            Assert.That(station.SshKey.Key, Is.Null, "A key was made before anything needed it.");

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting over SSH", () => SaidOf(id!));

            await Until(() => csms!.Requests("BootNotification").Length > 0, "A BootNotification over SSH");

            var key = station.SshKey.Key;

            Assert.Multiple(() => {

                Assert.That(key, Is.Not.Null, "No key was made to sign in with.");

                Assert.That(csms!.Logins.Select(login => login.User).Distinct(), Is.EqualTo(new[] { User_Id.Parse("cs001") }),
                            "The station did not sign in as the URL says.");

                Assert.That(csms.Logins.Last().Key, Is.EqualTo(key!.PublicKeyBlob),
                            "The station signed in with another key than its own.");

                Assert.That(station.Connections.Connections.Single().SshLearnedHostKey, Is.EqualTo(csms.Fingerprint),
                            "The host key shown on the first connection was not learned.");

                Assert.That(station.Connections.Connections.Single().SshHostKey, Is.Null,
                            "A learned host key was taken for a pin, without a signed pin set.");

                Assert.That(File.Exists(station.SshKey.Path), Is.True, "The key was not kept.");

            });

            // On probation: what the server asks is not executed.
            var reset = await csms!.Ask("Reset", new JObject(new JProperty("type", "Immediate")));

            Assert.Multiple(() => {
                Assert.That(reset[0].Value<Int32>(),   Is.EqualTo(4), $"A request was executed on probation: {reset}");
                Assert.That(reset[2].Value<String>(),  Is.EqualTo("SecurityError"));
                Assert.That(reset[3].Value<String>(),  Does.Contain("on probation"));
            });

        }

        #endregion

        #region (private) PinSet(Connection, Pins, Version, Signer, Destination = null, SignedAt = null, Others = null)

        /// <summary>
        /// A SetVariables request of SSHClientController for the given connection - its pins and their
        /// version - signed by the given key, or by none: as the CSMS sends it, with the message id it
        /// is to go under, which the signature names.
        /// </summary>
        /// <param name="Destination">Whom it is for, as the signature names it: the station's own id, unless said otherwise.</param>
        /// <param name="SignedAt">When it was signed: now, unless said otherwise.</param>
        /// <param name="Others">Entries of the connection beside the pin set, or instead of it where the pins are null.</param>
        private (JObject Payload, String Id) PinSet(String                                         Connection,
                                                    String?                                        Pins,
                                                    UInt64                                         Version,
                                                    ECCKeyPair?                                    Signer,
                                                    String?                                        Destination   = null,
                                                    DateTimeOffset?                                SignedAt      = null,
                                                    IEnumerable<(String Variable, String Value)>?  Others        = null)
        {

            var id      = Guid.NewGuid().ToString();

            var request = new SetVariablesRequest(
                              // To the station by its own id, which the signature names.
                              SourceRouting.To(Destination is not null ? NetworkingNode_Id.Parse(Destination) : station!.OCPPv2_1Node.Id),
                              [
                                  .. Pins is not null
                                         ? new[] {
                                               new SetVariableData(new Component("SSHClientController", Connection), new Variable("HostKeyPins"),        Pins),
                                               new SetVariableData(new Component("SSHClientController", Connection), new Variable("HostKeyPinsVersion"), Version.ToString())
                                           }
                                         : [],
                                  .. (Others ?? []).Select(other => new SetVariableData(new Component("SSHClientController", Connection), new Variable(other.Variable), other.Value))
                              ],
                              RequestId: Request_Id.Parse(id)
                          );

            if (Signer is not null)
                // Bound as the CSMS's adapter binds it: a signature names the
                // protocol version, and the station takes only one for its own.
                Assert.That(new SignaturePolicy().BindTo(NetworkingNode_Id.CSMS, protocols.OCPPv2_1.Version.WebSocketSubProtocolId).
                                SignRequestMessage(request, request.ToJSON(true), out var notSigned,
                                                   Signer.ToSignInfo1("CSMS", I18NString.Create("pin set"), SignedAt ?? DateTimeOffset.UtcNow)),
                            Is.True, notSigned);

            return (request.ToJSON(false), id);

        }

        #endregion

        #region ASignedPinSetConfirmsTheLearnedKeyAndEndsTheProbation()

        /// <summary>
        /// A key learned on probation is confirmed by a pin set that a signer the station believes signed:
        /// the probation ends, and what the server asks is executed again. An unsigned pin set, and one
        /// signed by a stranger, are refused; a pin set of no higher version is refused.
        /// </summary>
        [Test]
        public async Task ASignedPinSetConfirmsTheLearnedKeyAndEndsTheProbation()
        {

            var signer    = ECCKeyPair.GenerateKeys()!;
            var stranger  = ECCKeyPair.GenerateKeys()!;

            Assert.That(station!.Connections.TryAddPinSetSigner(Convert.ToBase64String(signer.PublicKeyBytes), "The CSMS", out var error, out _),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                             out var id, out error,
                                                             SshTrust: new SshTrustSettings("HostKey", null, null)),
                        Is.True, error);

            await Start();

            await Until(() => station.Connections.Connections.Single().SshLearnedHostKey is not null, "Learning the host key", () => SaidOf(id!));

            var unsigned  = await csms!.Ask("SetVariables", PinSet(id!, csms.Fingerprint, 1, null));
            var strange   = await csms.  Ask("SetVariables", PinSet(id!, csms.Fingerprint, 1, stranger));

            Assert.Multiple(() => {
                Assert.That(unsigned[0].Value<Int32>(), Is.EqualTo(3), unsigned.ToString());
                Assert.That(unsigned[2]!["setVariableResult"]![0]!.Value<String>("attributeStatus"),  Is.EqualTo("Rejected"));
                Assert.That(unsigned[2]!["setVariableResult"]![0]!["attributeStatusInfo"]!.Value<String>("reasonCode"), Is.EqualTo("Unsigned"));
                Assert.That(strange [2]!["setVariableResult"]![0]!["attributeStatusInfo"]!.Value<String>("reasonCode"), Is.EqualTo("Unsigned"));
                Assert.That(station.Connections.Connections.Single().SshLearnedHostKey, Is.EqualTo(csms.Fingerprint), "An unsigned pin set ended the probation.");
            });

            var confirmed = await csms.Ask("SetVariables", PinSet(id!, csms.Fingerprint, 1, signer));

            Assert.Multiple(() => {
                Assert.That(confirmed[2]!["setVariableResult"]!.Select(result => result.Value<String>("attributeStatus")), Is.All.EqualTo("Accepted"), confirmed.ToString());
                Assert.That(station.Connections.Connections.Single().SshHostKey,         Is.EqualTo(csms.Fingerprint));
                Assert.That(station.Connections.Connections.Single().SshLearnedHostKey,  Is.Null);
                Assert.That(station.Connections.Connections.Single().SshHostKeysVersion, Is.EqualTo(1));
            });

            // Off probation: what the server asks is executed, and an older pin set does not come back.
            var heartbeat = await csms.Ask("TriggerMessage", new JObject(new JProperty("requestedMessage", "Heartbeat")));
            var replayed  = await csms.Ask("SetVariables", PinSet(id!, csms.Fingerprint, 1, signer));

            Assert.Multiple(() => {
                Assert.That(heartbeat[0].Value<Int32>(), Is.EqualTo(3), $"A request was refused after the probation ended: {heartbeat}");
                Assert.That(replayed[2]!["setVariableResult"]![0]!.Value<String>("attributeStatus"), Is.EqualTo("Rejected"));
                Assert.That(replayed[2]!["setVariableResult"]![0]!["attributeStatusInfo"]!.Value<String>("additionalInfo"), Does.Contain("only a higher one is taken"));
            });

        }

        #endregion

        #region AConnectionThatLearnedItsHostKey_IsGatedBeforeAnythingIsSaid()

        /// <summary>
        /// The connection over SSH that learned its server's host key on first use is on probation
        /// before the host key learned is said in the log: a request of its server while it is being
        /// said meets the gate of the probation.
        /// </summary>
        [Test]
        public async Task AConnectionThatLearnedItsHostKey_IsGatedBeforeAnythingIsSaid()
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error,
                                                              SshTrust: new SshTrustSettings("HostKey", null, null)),
                        Is.True, error);

            // What the gate would say of a request of that server while the
            // station says that it learned the host key.
            var onProbationWhileSaid = new List<Int32>();

            station.Log.OnLogged += entry => {
                if (entry.Message.Contains("learned the host key"))
                    lock (onProbationWhileSaid)
                        onProbationWhileSaid.Add(station.Probations.OfEndpoint(id!).Count);
            };

            await Start();

            await Until(() => station.Connections.Connections.Single().SshLearnedHostKey is not null, "Learning the host key", () => SaidOf(id!));

            await Until(() => { lock (onProbationWhileSaid) return onProbationWhileSaid.Count > 0; }, "Saying that the host key was learned");

            lock (onProbationWhileSaid)
                Assert.That(onProbationWhileSaid, Is.All.GreaterThan(0),
                            "While the station said it learned the host key, the connection was not on probation yet: a request of its server got through.");

        }

        #endregion

        #region APinSetWithoutTheLearnedHostKey_LeavesNoGapAtTheGate()

        /// <summary>
        /// A signed pin set without the host key learned: the connection to the server refused is not
        /// believed any more before anything is said of it - while the station says so, a request of
        /// that server is refused - and it is closed.
        /// </summary>
        [Test]
        public async Task APinSetWithoutTheLearnedHostKey_LeavesNoGapAtTheGate()
        {

            var signer       = ECCKeyPair.GenerateKeys()!;
            var someoneElse  = SshFingerprint.Sha256(SshHostKey.GenerateEd25519().PublicKeyBlob);

            Assert.That(station!.Connections.TryAddPinSetSigner(Convert.ToBase64String(signer.PublicKeyBytes), "The CSMS", out var error, out _),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                             out var id, out error,
                                                             SshTrust: new SshTrustSettings("HostKey", null, null)),
                        Is.True, error);

            await Start();

            await Until(() => station.Connections.Connections.Single().SshLearnedHostKey is not null && station.Probations.OfEndpoint(id!).Count > 0,
                        "Learning the host key", () => SaidOf(id!));

            var onProbation       = station.Probations.OfEndpoint(id!);
            var refusedWhileSaid  = new List<Boolean>();

            station.Log.OnLogged += entry => {
                if (entry.Message.Contains("does not have the host key"))
                    lock (refusedWhileSaid)
                        refusedWhileSaid.Add(onProbation.All(connection => station.Probations.TryGetNotBelieved(connection, out _)));
            };

            _ = csms!.Ask("SetVariables", PinSet(id!, someoneElse, 1, signer));

            await Until(() => { lock (refusedWhileSaid) return refusedWhileSaid.Count > 0; }, "Saying that the pin set refuses the server", () => SaidOf(id!));

            lock (refusedWhileSaid)
                Assert.That(refusedWhileSaid, Is.All.True,
                            "While the station said the pin set refuses the server, that server's connection was neither on probation nor not believed: its requests got through.");

        }

        #endregion

        #region APinSetIsTakenWithoutAClock_ForTheStationByItsLogin_AndTheTrustWithinTheTimeWindow()

        /// <summary>
        /// A pin set is taken whenever it was signed - a month before - as one over TLS is: its version
        /// keeps an older one from coming back. It may name the station by its login, as its CSMS knows it
        /// on that connection, and not as another station. What has no version - TrustOnFirstUse,
        /// ProbationTime, OnPinMismatch - is still held to the time window.
        /// </summary>
        [Test]
        public async Task APinSetIsTakenWithoutAClock_ForTheStationByItsLogin_AndTheTrustWithinTheTimeWindow()
        {

            var signer    = ECCKeyPair.GenerateKeys()!;

            Assert.That(station!.Connections.TryAddPinSetSigner(Convert.ToBase64String(signer.PublicKeyBytes), "The CSMS", out var error, out _),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                             out var id, out error,
                                                             SshTrust: new SshTrustSettings("HostKey", null, null)),
                        Is.True, error);

            await Start();

            await Until(() => station.Connections.Connections.Single().SshLearnedHostKey is not null, "Learning the host key", () => SaidOf(id!));

            var monthAgo  = DateTimeOffset.UtcNow - TimeSpan.FromDays(30);

            var another   = await csms!.Ask("SetVariables", PinSet(id!, csms.Fingerprint, 1, signer, Destination: "cs002", SignedAt: monthAgo));
            var byLogin   = await csms.  Ask("SetVariables", PinSet(id!, csms.Fingerprint, 1, signer, Destination: "cs001", SignedAt: monthAgo));
            var oldTrust  = await csms.  Ask("SetVariables", PinSet(id!, null, 0, signer, SignedAt: monthAgo, Others: [ ("ProbationTime", "120") ]));
            var newTrust  = await csms.  Ask("SetVariables", PinSet(id!, null, 0, signer, Others: [ ("ProbationTime", "120") ]));

            static String? Reason(JArray Answer)
                => Answer[2]!["setVariableResult"]![0]!["attributeStatusInfo"]?.Value<String>("reasonCode");

            Assert.Multiple(() => {
                Assert.That(Reason(another),                                              Is.EqualTo("Unsigned"), another.ToString());
                Assert.That(byLogin[2]!["setVariableResult"]!.Select(result => result.Value<String>("attributeStatus")),
                                                                                          Is.All.EqualTo("Accepted"), byLogin.ToString());
                Assert.That(station.Connections.Connections.Single().SshHostKey,          Is.EqualTo(csms.Fingerprint));
                Assert.That(station.Connections.Connections.Single().SshHostKeysVersion,  Is.EqualTo(1));
                Assert.That(Reason(oldTrust),                                             Is.EqualTo("OutOfTime"), oldTrust.ToString());
                Assert.That(newTrust[2]!["setVariableResult"]![0]!.Value<String>("attributeStatus"),
                                                                                          Is.EqualTo("Accepted"), newTrust.ToString());
                Assert.That(station.Connections.Connections.Single().SshProbationTime,    Is.EqualTo(TimeSpan.FromSeconds(120)));
            });

        }

        #endregion

        #region ASignedPinSetSaysHowSSHFPRecordsAreTaken_AndOnlyClearsTheHostKeysAdoptedFromThem()

        /// <summary>
        /// SSHFP, SSHFPUpdates and SSHFPHostKeyPins of SSHClientController are what TrustOnFirstUse
        /// is: they say how far the server is believed beyond its pins, so a signed pin set says them,
        /// within the time window of its signature - an unsigned one and one signed a month before do
        /// not. The host keys adopted from SSHFP records are written by the station from the records
        /// alone: a pin set only clears them, and the next login adopts anew (white paper "SSH Host
        /// Key Fingerprints in the DNS", section 9).
        /// </summary>
        [Test]
        public async Task ASignedPinSetSaysHowSSHFPRecordsAreTaken_AndOnlyClearsTheHostKeysAdoptedFromThem()
        {

            var signer    = ECCKeyPair.GenerateKeys()!;

            Assert.That(station!.Connections.TryAddPinSetSigner(Convert.ToBase64String(signer.PublicKeyBytes), "The CSMS", out var error, out _),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                             out var id, out error,
                                                             SshTrust: new SshTrustSettings("HostKey", null, null)),
                        Is.True, error);

            await Start();

            await Until(() => station.Connections.Connections.Single().SshLearnedHostKey is not null, "Learning the host key", () => SaidOf(id!));

            // Adopted as a login believed by SSHFP records adopts it - 127.0.0.1 has none to look up.
            Assert.That(station.Connections.TryAdoptSshFPHostKeyPins(id!, URL.Parse(SshURL()), [], [ csms!.Fingerprint ], out error),
                        Is.True, error);

            ConnectionEntry Entry()
                => station.Connections.Connections.Single();

            static String?  Reason(JArray Answer, Int32 Index = 0)
                => Answer[2]!["setVariableResult"]![Index]!["attributeStatusInfo"]?.Value<String>("reasonCode");

            static String[] Statuses(JArray Answer)
                => [ .. Answer[2]!["setVariableResult"]!.Select(result => result.Value<String>("attributeStatus")!) ];

            var monthAgo  = DateTimeOffset.UtcNow - TimeSpan.FromDays(30);

            var unsigned  = await csms.Ask("SetVariables", PinSet(id!, null, 0, null,                        Others: [ ("SSHFP", "Off") ]));
            var tooOld    = await csms.Ask("SetVariables", PinSet(id!, null, 0, signer, SignedAt: monthAgo,   Others: [ ("SSHFP", "Off") ]));

            Assert.Multiple(() => {
                Assert.That(Reason(unsigned),          Is.EqualTo("Unsigned"),   unsigned.ToString());
                Assert.That(Reason(tooOld),            Is.EqualTo("OutOfTime"),  tooOld.  ToString());
                Assert.That(Entry().SshFPLevel,        Is.EqualTo(SSHFPLevel.DNSSEC));
            });

            var level     = await csms.Ask("SetVariables", PinSet(id!, null, 0, signer, Others: [ ("SSHFP", "Resolver"), ("SSHFPUpdates", "FollowAndReport") ]));

            Assert.Multiple(() => {
                Assert.That(Statuses(level),           Is.All.EqualTo("Accepted"), level.ToString());
                Assert.That(Entry().SshFPLevel,        Is.EqualTo(SSHFPLevel.Resolver));
                Assert.That(Entry().SshFPUpdates,      Is.EqualTo(SSHFPUpdates.FollowAndReport));
                Assert.That(Entry().SshFPHostKeyPins,  Is.EqualTo(new[] { csms.Fingerprint }), "saying the level took the adopted host keys away");
            });

            var written   = await csms.Ask("SetVariables", PinSet(id!, null, 0, signer, Others: [ ("SSHFPHostKeyPins", "SHA256:" + new String('Q', 43)) ]));

            Assert.Multiple(() => {
                Assert.That(Statuses(written),         Is.All.EqualTo("Rejected"), written.ToString());
                Assert.That(Entry().SshFPHostKeyPins,  Is.EqualTo(new[] { csms.Fingerprint }), "a pin set wrote an adopted host key");
            });

            var cleared   = await csms.Ask("SetVariables", PinSet(id!, null, 0, signer, Others: [ ("SSHFPHostKeyPins", "") ]));

            Assert.Multiple(() => {
                Assert.That(Statuses(cleared),         Is.All.EqualTo("Accepted"), cleared.ToString());
                Assert.That(Entry().SshFPHostKeyPins,  Is.Empty);
                Assert.That(Entry().SshFPLevel,        Is.EqualTo(SSHFPLevel.Resolver), "clearing the adopted host keys changed the level");
            });

        }

        #endregion

        #region AKeyIsRotatedWhenTheCSMSAsksAndConfirms()

        /// <summary>
        /// TriggerMessage "SignSSHKey": the station makes a next key and shows it in SignSSHKey, keeps
        /// signing in with the current one, and takes the next one once SSHKeySigned confirms it.
        /// </summary>
        [Test]
        public async Task AKeyIsRotatedWhenTheCSMSAsksAndConfirms()
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: csms!.Fingerprint),
                        Is.True, error);

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting over SSH", () => SaidOf(id!));

            var before   = station.SshKey.PublicKeyLine;
            var trigger  = await csms.Ask("TriggerMessage", new JObject(new JProperty("requestedMessage", "CustomTrigger"),
                                                                        new JProperty("customTrigger",    "SignSSHKey")));

            Assert.That(trigger[2]!.Value<String>("status"), Is.EqualTo("Accepted"), trigger.ToString());

            await Until(() => csms.Requests("SignSSHKey").Length > 0, "A SignSSHKey");

            var shown    = csms.Requests("SignSSHKey")[0][3]!;
            var next     = shown.Value<String>("publicKey")!;

            Assert.Multiple(() => {
                Assert.That(shown.Value<String>("purpose"),    Is.EqualTo("Station"));
                Assert.That(next,                              Is.Not.EqualTo(before));
                Assert.That(station.SshKey.PublicKeyLine,      Is.EqualTo(before), "The next key signed in before it was confirmed.");
            });

            var stranger = await csms.Ask("SSHKeySigned", new JObject(new JProperty("purpose", "OCPP"), new JProperty("publicKey", "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIStranger")));
            var signed   = await csms.Ask("SSHKeySigned", new JObject(new JProperty("purpose", "Station"), new JProperty("publicKey", next)));

            Assert.Multiple(() => {
                Assert.That(stranger[2]!.Value<String>("status"),  Is.EqualTo("Rejected"));
                Assert.That(signed  [2]!.Value<String>("status"),  Is.EqualTo("Accepted"), signed.ToString());
                Assert.That(station.SshKey.PublicKeyLine!.Split(' ')[1], Is.EqualTo(next.Split(' ')[1]), "The confirmed key was not taken.");
                Assert.That(File.Exists(station.SshKey.PendingPath), Is.False);
            });

        }

        #endregion

        #region AKeyOfAFileServerIsShownAndConfirmedOverOCPP()

        /// <summary>
        /// The key of a login at a file server is read by the CSMS in a
        /// SignSSHKey that names the file server and the login, and is used once
        /// an SSHKeySigned naming both confirms it - and not before, and not by
        /// another key or another login.
        /// </summary>
        [Test]
        public async Task AKeyOfAFileServerIsShownAndConfirmedOverOCPP()
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: csms!.Fingerprint),
                        Is.True, error);

            await Start();
            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting over SSH", () => SaidOf(id!));

            // A file server of the station, with two logins - set on the station itself.
            var held = await station.TryUpdateSSHPeers(peers => JArray.Parse($$"""
                           [ {
                               "id":             "files",
                               "address":        "logs.example.org",
                               "hostKeyPins":    [ "SHA256:{{new String('A', 43)}}" ],
                               "fileTransfers":  { "directions": [ "upload" ], "users": [ "cs001", "cs001-fw" ], "uploadPaths": [ "/upload/" ] }
                           } ]
                           """));

            Assert.That(held.Error, Is.Null);

            const String url = "sftp://cs001@logs.example.org/upload/";

            Assert.That(station.JudgeFileTransfer(url, cloud.charging.open.protocols.WWCP.Node.SecureShell.FileTransferDirections.Upload).Why, Does.Contain("not confirmed"));

            // Asked for one of them ...
            var one = await csms.Ask("TriggerMessage", new JObject(new JProperty("requestedMessage", "CustomTrigger"),
                                                                   new JProperty("customTrigger",    "SignSSHKey:SFTP:files:cs001")));

            Assert.That(one[2]!.Value<String>("status"), Is.EqualTo("Accepted"), one.ToString());
            await Until(() => csms.Requests("SignSSHKey").Length == 1, "A SignSSHKey");

            var shown = csms.Requests("SignSSHKey")[0][3]!;
            var line  = shown.Value<String>("publicKey")!;

            Assert.Multiple(() => {
                Assert.That(shown.Value<String>("purpose"),  Is.EqualTo("SFTP"));
                Assert.That(shown.Value<String>("peer"),     Is.EqualTo("files"));
                Assert.That(shown.Value<String>("login"),    Is.EqualTo("cs001"));
                Assert.That(line,                            Is.EqualTo(station.FileTransferPublicKey("files", User_Id.Parse("cs001"))));
                Assert.That(line,                            Does.EndWith(" cs001@files"));
            });

            // ... for a login that is none ...
            var none = await csms.Ask("TriggerMessage", new JObject(new JProperty("requestedMessage", "CustomTrigger"),
                                                                    new JProperty("customTrigger",    "SignSSHKey:SFTP:files:somebody")));

            Assert.That(none[2]!.Value<String>("status"), Is.EqualTo("Rejected"), none.ToString());

            // ... and for all of them.
            var all = await csms.Ask("TriggerMessage", new JObject(new JProperty("requestedMessage", "CustomTrigger"),
                                                                   new JProperty("customTrigger",    "SignSSHKey:SFTP")));

            Assert.That(all[2]!.Value<String>("status"), Is.EqualTo("Accepted"), all.ToString());
            await Until(() => csms.Requests("SignSSHKey").Length == 3, "A SignSSHKey for each login");

            Assert.That(csms.Requests("SignSSHKey").Skip(1).Select(request => request[3]!.Value<String>("login")),
                        Is.EquivalentTo(new[] { "cs001", "cs001-fw" }));

            // Confirmed: by the key of that login at that file server, and by nothing else.
            JObject Signed(String PublicKey, String? Peer, String? Login)
            {
                var json = new JObject(new JProperty("purpose", "SFTP"), new JProperty("publicKey", PublicKey));
                if (Peer  is not null) json.Add("peer",  Peer);
                if (Login is not null) json.Add("login", Login);
                return json;
            }

            var stranger     = await csms.Ask("SSHKeySigned", Signed("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIStranger", "files",   "cs001"));
            var otherLogin   = await csms.Ask("SSHKeySigned", Signed(line,                                            "files",   "cs001-fw"));
            var otherServer  = await csms.Ask("SSHKeySigned", Signed(line,                                            "nowhere", "cs001"));
            var halfNamed    = await csms.Ask("SSHKeySigned", Signed(line,                                            "files",   null));

            Assert.Multiple(() => {
                Assert.That(stranger   [2]!.Value<String>("status"),  Is.EqualTo("Rejected"));
                Assert.That(otherLogin [2]!.Value<String>("status"),  Is.EqualTo("Rejected"));
                Assert.That(otherServer[2]!.Value<String>("status"),  Is.EqualTo("Rejected"));
                Assert.That(halfNamed  [2]!.Value<String>("status"),  Is.EqualTo("Rejected"));
                Assert.That(station.IsFileTransferKeyConfirmed("files", User_Id.Parse("cs001")),     Is.False);
                Assert.That(station.IsFileTransferKeyConfirmed("files", User_Id.Parse("cs001-fw")),  Is.False);
            });

            var signed = await csms.Ask("SSHKeySigned", Signed(line, "files", "cs001"));

            Assert.Multiple(() => {
                Assert.That(signed[2]!.Value<String>("status"),                       Is.EqualTo("Accepted"), signed.ToString());
                Assert.That(station.IsFileTransferKeyConfirmed("files", User_Id.Parse("cs001")),     Is.True);
                Assert.That(station.IsFileTransferKeyConfirmed("files", User_Id.Parse("cs001-fw")),  Is.False, "the other login's key is not confirmed by it");
                Assert.That(station.JudgeFileTransfer(url, cloud.charging.open.protocols.WWCP.Node.SecureShell.FileTransferDirections.Upload).IsAllowed, Is.True, "a request for that login is carried out now");
            });

        }

        #endregion

        #region ANoPinAndNoTrustOnFirstUseIsNotConnected()

        /// <summary>
        /// A connection that pins nothing and does not trust on first use is
        /// not connected at all - nothing is tried: nothing would say which server to believe.
        /// </summary>
        [Test]
        public async Task ANoPinAndNoTrustOnFirstUseIsNotConnected()
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error),
                        Is.True, error);

            await Start();

            Assert.Multiple(() => {
                Assert.That(station.ConnectionStates[id!].Status,  Is.EqualTo(ConnectionStatus.NotConnected), SaidOf(id!));
                Assert.That(SaidOf(id!),                            Does.Contain("pins no host key and does not trust on first use"));
                Assert.That(csms!.Logins,                           Is.Empty);
            });

        }

        #endregion

        #region AProbationThatRunsOutForgetsTheKeyAndLearnsAgain()

        /// <summary>
        /// Where no signed pin set confirms a learned host key within the
        /// probation, it is forgotten, the connection is made anew, and the
        /// key of the next first handshake is learned.
        /// </summary>
        [Test]
        public async Task AProbationThatRunsOutForgetsTheKeyAndLearnsAgain()
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error,
                                                              SshTrust: new SshTrustSettings("HostKey", null, 2)),
                        Is.True, error);

            await Start();

            await Until(() => station.Connections.Connections.Single().SshLearnedHostKey is not null, "Learning the host key", () => SaidOf(id!));

            var learnedAt = station.Connections.Connections.Single().SshLearnedAt;

            await Until(() => station.Connections.Connections.Single().SshLearnedAt is DateTimeOffset at && at > learnedAt!.Value,
                        "Learning it again after the probation ran out", () => SaidOf(id!));

            await Until(() => csms!.Hellos >= 2, "The connection made anew");

            Assert.That(station.Connections.Connections.Single().SshLearnedHostKey, Is.EqualTo(csms!.Fingerprint));

        }

        #endregion

        #region AProbationThatRunsOut_LeavesNoGapAtTheGate()

        /// <summary>
        /// Where a probation runs out, the server nobody confirmed is not believed before anything is
        /// said of it: while the log says the host key is forgotten, a request of that server is refused.
        /// </summary>
        [Test]
        public async Task AProbationThatRunsOut_LeavesNoGapAtTheGate()
        {

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error,
                                                              SshTrust: new SshTrustSettings("HostKey", null, 2)),
                        Is.True, error);

            await Start();

            await Until(() => station.Connections.Connections.Single().SshLearnedHostKey is not null && station.Probations.OfEndpoint(id!).Count > 0,
                        "Learning the host key", () => SaidOf(id!));

            var onProbation       = station.Probations.OfEndpoint(id!);
            var refusedWhileSaid  = new List<Boolean>();

            station.Log.OnLogged += entry => {
                if (entry.Message.Contains("no signed pin set confirmed the host key"))
                    lock (refusedWhileSaid)
                        refusedWhileSaid.Add(onProbation.All(connection => station.Probations.TryGetNotBelieved(connection, out _)));
            };

            await Until(() => { lock (refusedWhileSaid) return refusedWhileSaid.Count > 0; }, "Saying that the probation ran out", () => SaidOf(id!));

            lock (refusedWhileSaid)
                Assert.That(refusedWhileSaid, Is.All.True,
                            "While the station said the probation ran out, the connection to the server nobody confirmed was neither on probation nor not believed: its requests got through.");

        }

        #endregion

        #region AMismatchIsBelievedOnlyWhereOnPinMismatchSaysSo()

        /// <summary>
        /// A host key that matches no pin is believed where OnPinMismatch says
        /// to record it - and never where a password may be sent.
        /// </summary>
        [Test]
        public async Task AMismatchIsBelievedOnlyWhereOnPinMismatchSaysSo()
        {

            var someoneElse = SshFingerprint.Sha256(SshHostKey.GenerateEd25519().PublicKeyBlob);

            Assert.That(station!.Connections.TryAddPasswordAuthentication(User_Id.Parse("cs002"), "not-the-real-one", I18NString.Create("A Basic login"), out var basic, out var error),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("Recorded"), URL.Parse(SshURL()), "CSMS", true, null, null, out var recorded, out error,
                                                             SshHostKey: someoneElse, SshTrust: new SshTrustSettings(null, "Record", null)),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("With a password"), URL.Parse(SshURL("cs002")), "CSMS", true, basic, null, out var withPassword, out error,
                                                             SshHostKey: someoneElse, SshTrust: new SshTrustSettings(null, "Accept", null)),
                        Is.True, error);

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(recorded!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting with a mismatch recorded", () => SaidOf(recorded!));

            await Until(() => station.ConnectionStates.TryGetValue(withPassword!, out var state) && state.Status == ConnectionStatus.Refused,
                        "Refusing a mismatch where a password may be sent", () => SaidOf(withPassword!));

            Assert.Multiple(() => {
                Assert.That(SaidOf(withPassword!),  Does.Contain("a password is never sent to a server that is not believed"));
                Assert.That(csms!.Logins.Select(login => login.User), Has.None.EqualTo(User_Id.Parse("cs002")), "A password went to a server that was not believed.");
            });

        }

        #endregion

        #region AServerThatKeepsTheOtherConnectionIsTriedAgainAfterItsRetryAfter()

        /// <summary>
        /// A server that keeps another connection of the station's identity
        /// answers "connection-exists" with when to come back: not final, and
        /// tried again no earlier than that.
        /// </summary>
        [Test]
        public async Task AServerThatKeepsTheOtherConnectionIsTriedAgainAfterItsRetryAfter()
        {

            csms!.RefuseHello = before => before == 0
                                              ? SshHelloVerdict.Refuse(SshMessageRefusal.ConnectionExists, "cs001 is connected, and answers.", TimeSpan.FromSeconds(2))
                                              : null;

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: csms.Fingerprint),
                        Is.True, error);

            var started = DateTimeOffset.UtcNow;

            await Start();

            Assert.That(station.ConnectionStates[id!].Status, Is.EqualTo(ConnectionStatus.Trying), SaidOf(id!));
            Assert.That(SaidOf(id!), Does.Contain("tried again in 2 s at the earliest"));

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting after the retryAfter", () => SaidOf(id!));

            Assert.That(DateTimeOffset.UtcNow - started, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(1.9)), "It came back before the server said.");

        }

        #endregion

        #region AServerShowingAnotherHostKeyIsNotBelieved()

        /// <summary>
        /// A server that shows another host key than the one pinned is not
        /// believed, nothing is signed in, and it is tried again only after a
        /// long while (Achim, 2026-12-02; see FinalAnswersTests).
        /// </summary>
        [Test]
        public async Task AServerShowingAnotherHostKeyIsNotBelieved()
        {

            var someoneElse = SshFingerprint.Sha256(SshHostKey.GenerateEd25519().PublicKeyBlob);

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: someoneElse),
                        Is.True, error);

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Refused,
                        "Refusing the server", () => SaidOf(id!));

            Assert.Multiple(() => {

                Assert.That(SaidOf(id!), Does.Contain("was not believed").And.Contain(csms!.Fingerprint).And.Contain(someoneElse));

                Assert.That(csms.Logins, Is.Empty, "The station signed in to a server it did not believe.");

                Assert.That(station.Connections.Connections.Single().SshHostKey, Is.EqualTo(someoneElse),
                            "The pin was changed by a server that showed another key.");

            });

        }

        #endregion

        #region AKeyItsSSHFPRecordsDoNotNameYet_IsTriedAgain_AndFollowedOnceTheyDo()

        /// <summary>
        /// A CSMS that shows a new host key before its SSHFP records name it -
        /// a key rotated while its records have not reached the name servers
        /// yet - is not believed, but not for good where the connection follows
        /// its records: it is tried again, the records looked up again before
        /// every attempt, and the key is followed once they name it (white
        /// paper "SSH Host Key Fingerprints in the DNS", section 6; Achim,
        /// 2026-12-11). Before, the first such refusal was final.
        /// </summary>
        [Test]
        public async Task AKeyItsSSHFPRecordsDoNotNameYet_IsTriedAgain_AndFollowedOnceTheyDo()
        {

            const String name = "csms.test";

            var before  = SshHostKey.GenerateEd25519();
            var record  = (ISshHostKey Key) => new SSHFP(DomainName.Parse(name + "."), DNSQueryClasses.IN, TimeSpan.FromMinutes(5),
                                                         SSHFP_Algorithm.Ed25519, SSHFP_FingerprintType.SHA256, SHA256.HashData(Key.PublicKeyBlob));

            var zone    = new InMemoryDNSZone().
                              Add(new SOA(DomainName.        Parse(name + "."),
                                          DNSQueryClasses.IN,
                                          TimeSpan.          FromHours(1),
                                          DomainName.        Parse("ns." + name + "."),
                                          SimpleEMailAddress.Parse("hostmaster@" + name),
                                          1,
                                          TimeSpan.          FromHours(1),
                                          TimeSpan.          FromMinutes(15),
                                          TimeSpan.          FromDays(7),
                                          TimeSpan.          FromMinutes(3))).
                              Add(new A(DomainName.Parse(name + "."), DNSQueryClasses.IN, TimeSpan.FromMinutes(5), IPv4Address.Localhost)).
                              Add([ record(before) ]);

            var dns     = new DNSServer(new AuthoritativeDNSRequestHandler(zone),
                                        new DNSServerOptions {
                                            EnableUDPUnicast    = false,
                                            EnableUDPMulticast  = false,
                                            EnableTCPUnicast    = true,
                                            TCPUnicastSocket    = new IPSocket(IPv4Address.Localhost, IPPort.Parse(0))
                                        });

            await dns.Start();

            try
            {

                String? error;

                Assert.That(station!.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                                   { "servers": [ { "id": "plain", "address": "127.0.0.1", "port": {{dns.ActiveTCPUnicastSocket!.Value.Port}}, "transport": "TCP", "queryTimeoutSeconds": 3 } ],
                                                                     "maxRetries": 0 }
                                                                   """), out error),
                            Is.True, error);

                TheStationsNameServersKnow(name);

                // Held to the key it adopted from the records before, and
                // following them - at Any, as the records come over TCP.
                Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse($"ssh://cs001@{name}:{csms!.Port}"), "CSMS", true, null, null,
                                                                 out var id, out error,
                                                                 SshFP: new SshFPSettings("any", "follow", true, [ SshFingerprint.Sha256(before.PublicKeyBlob) ])),
                            Is.True, error);

                await Start();

                await Until(() => SaidOf(id!).Contains("looked up again before it is tried again"),
                            "Not believing the CSMS, for now", () => SaidOf(id!));

                Assert.Multiple(() => {
                    Assert.That(station.ConnectionStates[id!].Status, Is.Not.EqualTo(ConnectionStatus.Refused), SaidOf(id!));
                    Assert.That(SaidOf(id!),                         Does.Contain(csms.Fingerprint).And.Not.Contain("that answer is final"));
                    Assert.That(csms.Logins,                         Is.Empty, "The station signed in to a server it did not believe.");
                });

                // The records of the new key reach the name server.
                zone.Remove(DNSServiceName.Parse(name + "."), DNSResourceRecordTypes.SSHFP);
                zone.Add([ record(csms.HostKey) ]);

                await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                            "Following the records once they name the key", () => SaidOf(id!));

                await Until(() => station.Connections.Connections.Single().SshFPHostKeyPins.SequenceEqual([ csms.Fingerprint ]),
                            "Writing the key followed down", () => String.Join(", ", station.Connections.Connections.Single().SshFPHostKeyPins));

                Assert.That(csms.Logins, Is.Not.Empty);

            }
            finally
            {
                await dns.Stop();
            }

        }

        #endregion

        #region AConnectionOffersTheKeysItNames_TheOneWhoseTimeCameLastFirst()

        /// <summary>
        /// A connection that names several keys offers its server those whose
        /// time has come, the one that came last first - and gets in with the
        /// one before it while the server does not know the new one yet. The
        /// key written down for a time to come is shown to nobody.
        /// </summary>
        [Test]
        public async Task AConnectionOffersTheKeysItNames_TheOneWhoseTimeCameLastFirst()
        {

            var own             = await station!.SshKey.MakeIfNeeded();
            var (next,  error1) = await station.SshKeys.MakeAsync("The key that follows");
            var (later, error2) = await station.SshKeys.MakeAsync("The key after that");

            Assert.That(next,  Is.Not.Null, error1);
            Assert.That(later, Is.Not.Null, error2);

            var now = station.TimeProvider.GetUtcNow();

            // Its authorized_keys still has the old line alone.
            csms!.LetsInOnly = own.PublicKeyBlob;

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                             out var id, out var error, SshHostKey: csms.Fingerprint,
                                                             Identities: [ new ConnectionIdentity(SshClientKeys.OwnId),
                                                                           new ConnectionIdentity(next!.Id,  now.AddHours(-1)),
                                                                           new ConnectionIdentity(later!.Id, now.AddDays(1)) ]),
                        Is.True, error);

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting over SSH with the key before the new one", () => SaidOf(id!));

            // In the order shown, each once.
            var shown = new List<String>();

            foreach (var login in csms.Logins)
            {
                var key = Convert.ToBase64String(login.Key);
                if (!shown.Contains(key))
                    shown.Add(key);
            }

            Assert.Multiple(() => {

                Assert.That(shown, Is.EqualTo(new[] { Convert.ToBase64String(next.Key.Key!.PublicKeyBlob), Convert.ToBase64String(own.PublicKeyBlob) }),
                            "The keys were not offered the one whose time came last first, or one was offered whose time has not come.");

                Assert.That(station.Log.Recent(500).Any(entry => entry.Message.Contains("2 SSH keys, offered in this order")), Is.True,
                            "What it signed in with is not in the log.");

            });

            // And a key a connection signs in with is not taken from under it.
            Assert.That(station.Connections.Connections.Single(connection => connection.Id == id).Warnings, Is.Empty);

        }

        #endregion

        #region AServerThatTakesPasswordsAloneIsSignedInToWithThePasswordOfTheConnection()

        /// <summary>
        /// A connection that names a login and password signs in with them
        /// at a server that turns its keys away: the keys are offered first,
        /// the password after - and only that one, as the login the URL
        /// names.
        /// </summary>
        [Test]
        public async Task AServerThatTakesPasswordsAloneIsSignedInToWithThePasswordOfTheConnection()
        {

            csms!.LetsIn         = false;
            csms. TakesPassword  = ("cs001", "the-password-of-cs001");

            Assert.That(station!.Connections.TryAddPasswordAuthentication(User_Id.Parse("cs001"), "the-password-of-cs001", I18NString.Create("CSMS over SSH"), out var login, out var error),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, login, null,
                                                             out var id, out error, SshHostKey: csms.Fingerprint),
                        Is.True, error);

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting over SSH with a password", () => SaidOf(id!));

            Assert.Multiple(() => {

                Assert.That(csms.Logins,     Is.Not.Empty, "The key was not offered before the password.");

                Assert.That(csms.Passwords.Distinct(), Is.EqualTo(new[] { ("cs001", "the-password-of-cs001") }),
                            "The password of the connection was not what the server was given.");

                Assert.That(station.Log.Recent(500).Any(entry => entry.Message.Contains("and the password of 'CSMS over SSH' where the server asks for one")), Is.True,
                            "What it signed in with is not in the log.");

            });

        }

        #endregion

        #region AConnectionThatOffersNoKey_SignsInWithItsPasswordAlone()

        /// <summary>
        /// A connection that says it offers no key shows its server none -
        /// not even this station's own - and signs in with its password.
        /// </summary>
        [Test]
        public async Task AConnectionThatOffersNoKey_SignsInWithItsPasswordAlone()
        {

            csms!.TakesPassword = ("cs001", "the-password-of-cs001");

            Assert.That(station!.Connections.TryAddPasswordAuthentication(User_Id.Parse("cs001"), "the-password-of-cs001", I18NString.Create("CSMS over SSH"), out var login, out var error),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, login, null,
                                                             out var id, out error, SshHostKey: csms.Fingerprint,
                                                             Identities: [ new ConnectionIdentity(SshClientKeys.NoneId) ]),
                        Is.True, error);

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting over SSH with a password and no key", () => SaidOf(id!));

            Assert.Multiple(() => {

                Assert.That(csms.Logins,    Is.Empty, "A key was offered by a connection that says it offers none.");
                Assert.That(csms.Passwords, Is.Not.Empty);

                Assert.That(station.Log.Recent(500).Any(entry => entry.Message.Contains("no SSH key as 'cs001', and the password of 'CSMS over SSH'")), Is.True,
                            "What it signed in with is not in the log.");

            });

        }

        #endregion

        #region AOneTimePasswordIsSentTheWayItsCredentialsSay(TakenAs, Bound, GetsIn)

        /// <summary>
        /// The one-time password of a TOTP secret signs in over SSH. Unbound
        /// it is the answer to a keyboard-interactive prompt, or a password,
        /// whichever the server asks for - and bound to the session where the
        /// server takes "totp@open.charging.cloud". Bound, it goes that way
        /// or not at all: a server that asks for a password is not given one
        /// that could be used elsewhere.
        /// </summary>
        [TestCase("password",                  false, true )]
        [TestCase("keyboard-interactive",      false, true )]
        [TestCase("totp@open.charging.cloud",  false, true )]
        [TestCase("totp@open.charging.cloud",  true,  true )]
        [TestCase("password",                  true,  false)]
        [TestCase("keyboard-interactive",      true,  false)]
        public async Task AOneTimePasswordIsSentTheWayItsCredentialsSay(String TakenAs, Boolean Bound, Boolean GetsIn)
        {

            const String secret = "a-shared-secret-for-cs001-over-ssh";

            csms!.LetsIn       = false;
            csms. TakesTOTP    = ("cs001", new TOTPConfig(secret, TimeSpan.FromSeconds(30), 12));
            csms. TakesTOTPAs  = TakenAs;

            Assert.That(station!.Connections.TryAddTOTPAuthentication(User_Id.Parse("cs001"), secret, I18NString.Create("One-time, over SSH"), out var login, out var error,
                                                                  ValiditySeconds: 30, Length: 12, TLSChannelBinding: Bound),
                        Is.True, error);

            Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, login, null,
                                                             out var id, out error, SshHostKey: csms.Fingerprint),
                        Is.True, error);

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) &&
                              state.Status == (GetsIn ? ConnectionStatus.Connected : ConnectionStatus.Refused),
                        GetsIn ? "Connecting over SSH with a one-time password" : "Being turned away without an unbound one-time password sent",
                        () => SaidOf(id!));

            Assert.Multiple(() => {

                if (GetsIn)
                    Assert.That(csms.Methods.Distinct(), Is.EqualTo(new[] { TakenAs }),
                                "The one-time password did not go the way the server takes it, and that way alone.");
                else
                    Assert.That(csms.Methods, Is.Empty,
                                "A one-time password bound to its session was sent unbound.");

                // What a password field carried is never the secret.
                Assert.That(csms.Passwords.Select(sent => sent.Password), Has.None.EqualTo(secret));

            });

        }

        #endregion

        #region ALoginNotTakenIsFinal()

        /// <summary>
        /// A server that does not let the station in is answered no, and is
        /// tried again only after a long while - as a WebSocket's 401 is
        /// (Achim, 2026-12-02; see FinalAnswersTests).
        /// </summary>
        [Test]
        public async Task ALoginNotTakenIsFinal()
        {

            csms!.LetsIn = false;

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: csms.Fingerprint),
                        Is.True, error);

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Refused,
                        "Being turned away", () => SaidOf(id!));

            Assert.That(SaidOf(id!), Does.Contain("did not let this station in").And.Contain("tried again in 5 min").And.Not.Contain("not tried again"));

        }

        #endregion

        #region AHostNameIsResolvedByTheStationsNameServers()

        /// <summary>
        /// The CSMS's host name is resolved with the station's DNS client - the
        /// name servers a CSMS and the web interface configure - and not with
        /// the resolver of the operating system, which does not know it.
        /// </summary>
        [Test]
        public async Task AHostNameIsResolvedByTheStationsNameServers()
        {

            TheStationsNameServersKnow("csms.test");

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse($"ssh://cs001@csms.test:{csms!.Port}"), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: csms.Fingerprint),
                        Is.True, error);

            // The test button first: it resolves as the connecting does.
            var test   = await station.TestConnection(I18NString.Create("CSMS over SSH"), $"ssh://cs001@csms.test:{csms.Port}", "CSMS");
            var steps  = String.Join("\n", test["steps"]!.Select(step => step.Value<String>("text")));

            Assert.That(test.Value<Boolean>("ok"), Is.True, steps);
            Assert.That(steps,                      Does.Contain("'csms.test' resolves to 127.0.0.1"));

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                        "Connecting to a name only the station's name servers know", () => SaidOf(id!));

        }

        #endregion

        #region ALoginTurnedAwayOnceTheCSMSIsUpIsFinal()

        /// <summary>
        /// A station that starts while its CSMS is down tries again by itself;
        /// a CSMS that then turns its login away is an answer, said as one, and
        /// tried again only after a long while. Before, attempts ahead of the first connection were
        /// heard of by nobody, and the station went on trying.
        /// </summary>
        [Test]
        public async Task ALoginTurnedAwayOnceTheCSMSIsUpIsFinal()
        {

            var port   = csms!.Port;
            var later  = SshHostKey.GenerateEd25519();

            await csms.DisposeAsync();

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse($"ssh://cs001@127.0.0.1:{port}"), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: SshFingerprint.Sha256(later.PublicKeyBlob)),
                        Is.True, error);

            await Start();

            Assert.That(station.ConnectionStates[id!].Status, Is.EqualTo(ConnectionStatus.Trying), SaidOf(id!));

            csms        = new SshCSMS(later) { LetsIn = false };
            await csms.Server.StartAsync(new IPSocket(IPv4Address.Localhost, port), CancellationToken.None);

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Refused,
                        "Being turned away once the CSMS is up", () => SaidOf(id!));

            Assert.That(SaidOf(id!), Does.Contain("did not let this station in").And.Contain("tried again in 5 min").And.Not.Contain("not tried again"));

            var logins = csms.Logins.Length;

            await Task.Delay(TimeSpan.FromSeconds(3));

            Assert.That(csms.Logins.Length, Is.EqualTo(logins), "The station went on trying a login that was turned away.");

        }

        #endregion

        #region TheOCPPSubsystemRefusedIsFinal()

        /// <summary>
        /// A server that lets the station in and refuses it the OCPP subsystem
        /// - an access rule that denies it, or no OCPP served there at all -
        /// answered no, and is tried again only after a long while. Before, the station took it for
        /// a server it could not reach, and signed in again and again.
        /// </summary>
        [Test]
        public async Task TheOCPPSubsystemRefusedIsFinal()
        {

            csms!.ServesOCPP = false;

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse(SshURL()), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: csms.Fingerprint),
                        Is.True, error);

            await Start();

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Refused,
                        "Being refused the OCPP subsystem", () => SaidOf(id!));

            Assert.That(SaidOf(id!), Does.Contain("refused it the OCPP subsystem").And.Contain("tried again in 5 min").And.Not.Contain("not tried again"));

            var logins = csms.Logins.Length;

            await Task.Delay(TimeSpan.FromSeconds(3));

            Assert.That(csms.Logins.Length, Is.EqualTo(logins), "The station went on signing in to a server that refused it the OCPP subsystem.");

        }

        #endregion

        #region TheOCPPSubsystemRefusedOnceTheCSMSIsUpIsFinal()

        /// <summary>
        /// The same of an attempt the station made by itself: it starts while
        /// its CSMS is down, and the CSMS that then comes up lets it in and
        /// refuses it the OCPP subsystem.
        /// </summary>
        [Test]
        public async Task TheOCPPSubsystemRefusedOnceTheCSMSIsUpIsFinal()
        {

            var port   = csms!.Port;
            var later  = SshHostKey.GenerateEd25519();

            await csms.DisposeAsync();

            Assert.That(station!.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse($"ssh://cs001@127.0.0.1:{port}"), "CSMS", true, null, null,
                                                              out var id, out var error, SshHostKey: SshFingerprint.Sha256(later.PublicKeyBlob)),
                        Is.True, error);

            await Start();

            Assert.That(station.ConnectionStates[id!].Status, Is.EqualTo(ConnectionStatus.Trying), SaidOf(id!));

            csms        = new SshCSMS(later) { ServesOCPP = false };
            await csms.Server.StartAsync(new IPSocket(IPv4Address.Localhost, port), CancellationToken.None);

            await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Refused,
                        "Being refused the OCPP subsystem once the CSMS is up", () => SaidOf(id!));

            Assert.That(SaidOf(id!), Does.Contain("refused it the OCPP subsystem").And.Contain("tried again in 5 min").And.Not.Contain("not tried again"));

            var logins = csms.Logins.Length;

            await Task.Delay(TimeSpan.FromSeconds(3));

            Assert.That(csms.Logins.Length, Is.EqualTo(logins), "The station went on signing in to a server that refused it the OCPP subsystem.");

        }

        #endregion

        #region ATimeServerOfTheCSMSSharesTheStationsConnectionToIt()

        /// <summary>
        /// SSHConnection Shared: the CSMS serves NTS-KE beside OCPP on its SSH
        /// listener, and the station's time server there makes its key exchange
        /// as one more channel of the one connection the station keeps to that
        /// host - signed in once, with the station's key, and the host key the
        /// one its connection entry holds it to. The host is an SSH peer of the
        /// station from when it is connected to: before, there is no key exchange,
        /// and nothing else is tried. After the key exchange the connection
        /// goes on, OCPP with it; and it is the one connection there ever was.
        /// </summary>
        [Test]
        public async Task ATimeServerOfTheCSMSSharesTheStationsConnectionToIt()
        {

            var ntpPort = FreeUDPPort();

            var time    = new NTSServer(NTSKEPort:           TestPorts.Free(),
                                        NTSPort:             ntpPort,
                                        MasterKeysFilePath:  null);

            try
            {

                await time.Start();

                csms!.Time = time;

                await AStationWithItsTimeAtTheCSMS(ntpPort);

                Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse($"ssh://cs001@csms.test:{csms.Port}"), "CSMS", true, null, null,
                                                                 out var id, out var error, SshHostKey: csms.Fingerprint),
                            Is.True, error);

                var model   = new NTSDeviceModel(station, Log: null);

                // Before the station connects: the host is no SSH peer yet.
                var before  = await station.SyncTimeAsync(station.NTSGroupOf("local")!);

                await Start();

                await Until(() => station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                            "Connecting over SSH", () => SaidOf(id!));

                // What OCPP's login asked of the authenticator - a key may be
                // asked about before it signs.
                var logins  = csms.Logins.Length;

                var after   = await station.SyncTimeAsync(station.NTSGroupOf("local")!);

                Assert.Multiple(() => {

                    Assert.That(before.Value<Boolean>("ok"),                                   Is.False, "a key exchange with a host that is no SSH peer yet");

                    Assert.That(after. Value<Boolean>("ok"),                                   Is.True,  after.ToString());
                    Assert.That(model.ClientValue("csms-time", "Mode"),                        Is.EqualTo("NTSSSH"));
                    Assert.That(model.ClientValue("csms-time", "SSHConnection"),               Is.EqualTo("Shared"));
                    Assert.That(model.ClientValue("csms-time", "SSHClientPublicKey"),          Is.EqualTo(station.SshKey.PublicKeyLine));
                    Assert.That(model.ClientValue("csms-time", "SSHHostKeyFingerprint"),       Is.EqualTo(csms.Fingerprint));
                    Assert.That(Int32.Parse(model.ClientValue("csms-time", "Cookies") ?? "0"), Is.GreaterThan(0));

                    Assert.That(csms.Logins.Length,                                            Is.EqualTo(logins), "the key exchange signed in again");
                    Assert.That(station.ConnectionStates[id!].Status,                          Is.EqualTo(ConnectionStatus.Connected), "OCPP went with the key exchange");

                    var peer = station.SSHPeerTo(DomainName.Parse("csms.test"));

                    Assert.That(peer,                                                          Is.Not.Null, "the CSMS's host is no SSH peer of the station");
                    Assert.That(peer?.Port,                                                    Is.EqualTo(csms.Port));
                    Assert.That(peer?.Connection.Made,                                         Is.EqualTo(1), "more than the one connection was made");
                    Assert.That(station.SSHPeers.Count(),                                      Is.EqualTo(1));
                    Assert.That(File.Exists(station.NTSKEClientKeyPath),                       Is.False, "a key of the node's own was made");

                });

            }
            finally
            {
                await time.ShutdownAsync();
            }

        }

        #endregion

        #region ATimeServerIsNotAskedOverAConnectionOnProbation()

        /// <summary>
        /// SSHConnection Shared over a connection whose host key was learned on
        /// first use: while it is on probation the station sends nothing but its
        /// BootNotification (section 10.4 of the white paper "OCPP-over-SSH"),
        /// and nothing but OCPP goes over the connection to a host held to no
        /// pinned key - so its time server makes no key exchange over it. Once a
        /// signed pin set confirms the key, it does.
        /// </summary>
        [Test]
        public async Task ATimeServerIsNotAskedOverAConnectionOnProbation()
        {

            var ntpPort = FreeUDPPort();

            var time    = new NTSServer(NTSKEPort:           TestPorts.Free(),
                                        NTSPort:             ntpPort,
                                        MasterKeysFilePath:  null);

            try
            {

                await time.Start();

                csms!.Time = time;

                await AStationWithItsTimeAtTheCSMS(ntpPort);

                var signer = ECCKeyPair.GenerateKeys()!;

                Assert.That(station!.Connections.TryAddPinSetSigner(Convert.ToBase64String(signer.PublicKeyBytes), "The CSMS", out var error, out _),
                            Is.True, error);

                Assert.That(station.Connections.TryAddConnection(I18NString.Create("CSMS over SSH"), URL.Parse($"ssh://cs001@csms.test:{csms.Port}"), "CSMS", true, null, null,
                                                                 out var id, out error,
                                                                 SshTrust: new SshTrustSettings("HostKey", null, null)),
                            Is.True, error);

                await Start();

                await Until(() => station.Connections.Connections.Single().SshLearnedHostKey is not null &&
                                  station.ConnectionStates.TryGetValue(id!, out var state) && state.Status == ConnectionStatus.Connected,
                            "Learning the host key", () => SaidOf(id!));

                var onProbation = await station.SyncTimeAsync(station.NTSGroupOf("local")!);

                var confirmed   = await csms.Ask("SetVariables", PinSet(id!, csms.Fingerprint, 1, signer));

                Assert.That(confirmed[2]!["setVariableResult"]!.Select(result => result.Value<String>("attributeStatus")), Is.All.EqualTo("Accepted"),
                            confirmed.ToString());

                var afterwards  = await station.SyncTimeAsync(station.NTSGroupOf("local")!);

                Assert.Multiple(() => {
                    Assert.That(onProbation.Value<Boolean>("ok"),     Is.False, $"a key exchange over a connection on probation: {onProbation}");
                    Assert.That(afterwards. Value<Boolean>("ok"),     Is.True,  afterwards.ToString());
                    Assert.That(station.ConnectionStates[id!].Status, Is.EqualTo(ConnectionStatus.Connected));
                });

            }
            finally
            {
                await time.ShutdownAsync();
            }

        }

        #endregion

        #region (private) AStationWithItsTimeAtTheCSMS(NTPPort)

        /// <summary>
        /// Instead of the station of the set-up, a station whose one time server
        /// is the CSMS's host, over the connection shared with it, with the name
        /// "csms.test" known to its name servers.
        /// </summary>
        private async Task AStationWithItsTimeAtTheCSMS(IPPort NTPPort)
        {

            await station!.DisposeAsync();

            station = TestStations.New(directory, new JObject(
                          new JProperty("nts", new JObject(
                              new JProperty("groups", new JObject(
                                  new JProperty("legal", new JObject(new JProperty("enabled", false))),
                                  new JProperty("local", new JObject(
                                      new JProperty("enabled",     true),
                                      new JProperty("minServers",  1),
                                      new JProperty("servers",     new JArray(new JObject(
                                          new JProperty("id",        "csms-time"),
                                          new JProperty("hostname",  "csms.test"),
                                          new JProperty("ntpPort",   NTPPort.ToUInt16()),
                                          new JProperty("ssh",       new JObject(new JProperty("connection", "shared")))
                                      )))
                                  ))
                              ))
                          ))
                      ));

            TheStationsNameServersKnow("csms.test");

        }

        #endregion

        #region AWebSocketsNameIsAskedOfTheStationsNameServersOnly()

        /// <summary>
        /// The connection test of a WebSocket resolves with the station's name
        /// servers as well, and goes no further where they know nothing: its
        /// TCP probe used to hand the name to the operating system, and so did
        /// its WebSocket client, which was given no DNS client.
        /// </summary>
        [Test]
        public async Task AWebSocketsNameIsAskedOfTheStationsNameServersOnly()
        {

            var name = DomainName.Parse("nowhere.test");

            station!.DNSClient.DNSCache.AddNoData(DNSServiceName.Parse(name.ToString()), DNSResourceRecordTypes.A,    TimeSpan.FromHours(1));
            station. DNSClient.DNSCache.AddNoData(DNSServiceName.Parse(name.ToString()), DNSResourceRecordTypes.AAAA, TimeSpan.FromHours(1));

            var test   = await station.TestConnection(I18NString.Create("Nowhere"), "ws://nowhere.test/cs001", "CSMS");
            var steps  = String.Join("\n", test["steps"]!.Select(step => step.Value<String>("text")));

            Assert.That(test.Value<Boolean>("ok"), Is.False, steps);
            Assert.That(steps, Does.Contain("could not be looked up with this station's name servers"));
            Assert.That(steps, Does.Not.Contain("TCP connection"), "Something was connected to although nothing was resolved.");

        }

        #endregion

        #region ATestOverSSHSaysWhichHostKeyItSawAndWritesNothing()

        /// <summary>
        /// A test of an ssh:// connection gets through, says which host key it
        /// was shown and which key this station signs in with, and writes
        /// nothing down.
        /// </summary>
        [Test]
        public async Task ATestOverSSHSaysWhichHostKeyItSawAndWritesNothing()
        {

            var result = await station!.TestConnection(I18NString.Create("CSMS over SSH"), SshURL(), "CSMS");

            var steps  = String.Join("\n", result["steps"]!.Select(step => step.Value<String>("text")));

            Assert.Multiple(() => {

                Assert.That(result.Value<Boolean>("ok"),  Is.True, steps);
                Assert.That(steps,                         Does.Contain(csms!.Fingerprint), "The host key shown was not said.");
                Assert.That(steps,                         Does.Contain(station.SshKey.PublicKeyLine!), "The key to hand the server was not said.");
                Assert.That(steps,                         Does.Contain("took ocpp2.1"));
                Assert.That(station.Connections.Connections, Is.Empty, "A test wrote something down.");

                // Asked in OCPP over the subsystem, and answered by the CSMS.
                Assert.That(result["ocpp"]?.Value<String>("request"),     Is.EqualTo("Heartbeat"));
                Assert.That(result["ocpp"]?.Value<Boolean>("answered"),   Is.True, steps);
                Assert.That(result["ocpp"]?["answer"]?[0]?.Value<Int32>(), Is.EqualTo(3), steps);
                Assert.That(steps,                                        Does.Match(@"Answered after \d+ ms: \[3,""test-"));

                // Each step with its stage: the host key shown is the server's
                // authentication, the subsystem taken the handshake.
                Assert.That(result["failedAt"],                           Is.Null);
                Assert.That(result["steps"]!.Select(step => step.Value<String>("stage")), Has.None.Null, steps);
                Assert.That(result["steps"]!.First(step => step.Value<String>("text")!.Contains(csms!.Fingerprint)).Value<String>("stage"),
                            Is.EqualTo(ChargingStation.TestStages.ServerAuthentication));
                Assert.That(result["steps"]!.First(step => step.Value<String>("text")!.Contains("took ocpp2.1")).Value<String>("stage"),
                            Is.EqualTo(ChargingStation.TestStages.Handshake));

                // Each stage passed said by a Notice: over SSH the server's host
                // key and the station's sign-in as well.
                var passed = result["steps"]!.Where (step => step.Value<String>("level") == "notice").
                                              Select(step => step.Value<String>("stage")).
                                              Distinct().
                                              ToArray();

                Assert.That(result["steps"]!.Select(step => step.Value<String>("stage")).Distinct(), Is.EquivalentTo(passed), steps);
                Assert.That(passed, Does.Contain(ChargingStation.TestStages.ServerAuthentication).
                                    And.Contain(ChargingStation.TestStages.ClientAuthentication), steps);

                // In the order they are gone through: the host key and the
                // sign-in before the subsystem, though one call makes them all.
                String[] order = [ ChargingStation.TestStages.Configuration,
                                   ChargingStation.TestStages.NameResolution,
                                   ChargingStation.TestStages.Connection,
                                   ChargingStation.TestStages.ServerAuthentication,
                                   ChargingStation.TestStages.ClientAuthentication,
                                   ChargingStation.TestStages.Handshake,
                                   ChargingStation.TestStages.Probe,
                                   ChargingStation.TestStages.Close ];

                Assert.That(result["steps"]!.Select(step => Array.IndexOf(order, step.Value<String>("stage"))),
                            Is.Ordered,
                            String.Join("\n", result["steps"]!.Select(step => $"{step.Value<String>("stage")}: {step.Value<String>("text")}")));

            });

        }

        #endregion

    }

}
