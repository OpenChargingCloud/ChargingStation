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
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using Org.BouncyCastle.Security;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.WebSocket;

using cloud.charging.open.protocols.WWCP.ChargingTickets;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.ChargingStation.CommandLine;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The station key (white paper "Charging Tickets", section 10.5): what the
    /// challenge a station signs for an app is signed with, before the app
    /// hands it a charging ticket. Made on first need; without a certificate
    /// it signs all the same, with the SHA-256 of its public key as the key
    /// identifier; certified by the CPO through SignCertificate of the type
    /// ChargingTicketCertificate over OCPP 2.1 and through the security
    /// extension over OCPP 1.6, once a CSMS accepted the station, again on a
    /// TriggerMessage - for the same key -, and made anew only on request.
    /// </summary>
    /// <remarks>
    /// A Hermod WebSocket server stands in for the CSMS, over ws://: it
    /// answers what a station sends at its start, accepts a SignCertificate,
    /// and asks the station what a test tells it to.
    /// </remarks>
    [TestFixture]
    public class StationKeyTests
    {

        #region (class) CSMS

        /// <summary>
        /// A CSMS of the least kind that takes a SignCertificate and asks the
        /// station what it is told to.
        /// </summary>
        private sealed class CSMS : IAsyncDisposable
        {

            private readonly ConcurrentQueue<JArray>     received  = new ();
            private volatile WebSocketServerConnection?  latest;

            public WebSocketServer  Server                 { get; }
            public IPPort           Port                   { get; }

            /// <summary>
            /// What it answers to SignCertificate.
            /// </summary>
            public String           SignCertificateStatus  { get; set; } = "Accepted";

            public CSMS()
            {

                this.Port  = TestPorts.Free();

                Server     = new WebSocketServer(HTTPPort:               Port,
                                                 RequireAuthentication:  false,
                                                 SecWebSocketProtocols:  [ "ocpp2.1", "ocpp1.6" ],
                                                 AutoStart:              true);

                Server.OnTextMessageReceived += async (timestamp, server, connection, frame, eventTrackingId, text, cancellationToken) => {

                    var message = JArray.Parse(text);

                    latest = connection;

                    received.Enqueue(message);

                    if (message[0].Value<Int32>() != 2)
                        return;

                    var answer = new JArray(3, message[1], message[2].Value<String>() switch {
                                     "BootNotification"  => new JObject(
                                                                new JProperty("status",       "Accepted"),
                                                                new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o")),
                                                                new JProperty("interval",     300)
                                                            ),
                                     "Heartbeat"         => new JObject(
                                                                new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o"))
                                                            ),
                                     "SignCertificate"   => new JObject(
                                                                new JProperty("status",       SignCertificateStatus)
                                                            ),
                                     _                   => new JObject()
                                 });

                    await Server.SendTextMessage(connection, answer.ToString(Formatting.None));

                };

            }

            /// <summary>
            /// The requests of the given action it was sent so far.
            /// </summary>
            public JArray[] Requests(String Action)
                => [.. received.Where(message => message[0].Value<Int32>() == 2 && message[2].Value<String>() == Action)];

            /// <summary>
            /// Send a request over the connection the station last said something
            /// on, and wait for what it answers.
            /// </summary>
            public async Task<JObject> Ask(String Action, JObject Payload)
            {

                var id = Guid.NewGuid().ToString("N");

                Assert.That(latest, Is.Not.Null, "No station is connected to this CSMS.");

                await Server.SendTextMessage(latest!, new JArray(2, id, Action, Payload).ToString(Formatting.None));

                var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);

                while (DateTimeOffset.UtcNow < until)
                {

                    var answer = received.FirstOrDefault(message => message[0].Value<Int32>() != 2 && message[1].Value<String>() == id);

                    if (answer is not null)
                    {
                        Assert.That(answer[0].Value<Int32>(), Is.EqualTo(3), $"{Action} was answered with an error: {answer.ToString(Formatting.None)}");
                        return (JObject) answer[2];
                    }

                    await Task.Delay(20);

                }

                Assert.Fail($"{Action} was not answered within 30 s.");
                return [];

            }

            public ValueTask DisposeAsync()
                => Server.DisposeAsync();

        }

        #endregion

        #region Data

        private const String      StationId  = "DE*GEF*S2";

        private String            directory  = "";
        private ChargingStation?  station;
        private CSMS?             csms;

        private X509Certificate2  cpoRoot    = default!;
        private X509Certificate2  otherRoot  = default!;

        private readonly List<X509Certificate2> certificates = [];

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeACSMSAndTheCPOsRoots()
        {

            directory  = TestStations.TemporaryDirectory("station-key");
            csms       = new CSMS();

            cpoRoot    = CA("The CPO's root for its stations' keys");
            otherRoot  = CA("Another CPO's root");

        }

        [TearDown]
        public async Task TakeThemAwayAgain()
        {

            if (station is not null)
                await station.DisposeAsync();

            if (csms is not null)
                await csms.DisposeAsync();

            foreach (var certificate in certificates)
                certificate.Dispose();

            certificates.Clear();

            // Among the certificates above too: disposed twice does no harm.
            cpoRoot.  Dispose();
            otherRoot.Dispose();

            station  = null;
            csms     = null;

            TestStations.Remove(directory);

        }

        #endregion

        #region (private) Helpers

        /// <summary>
        /// A station of DE*GEF in Germany with an EVSE of an id in the roaming
        /// networks - one that starts charges on tickets by itself - and, but
        /// where not, the given station id.
        /// </summary>
        private static JObject Configuration(String? Id = StationId)
        {

            var configuration = TestStations.Offline;

            var @operator = new JObject(
                                new JProperty("name",     "GraphDefined"),
                                new JProperty("partyId",  "DE*GEF"),
                                new JProperty("country",  "DE")
                            );

            if (Id is not null)
                @operator.Add(new JProperty("stationId", Id));

            configuration.Add(new JProperty("operator", @operator));

            configuration.Add(new JProperty("evses", new JArray(new JObject(
                new JProperty("id",                 1),
                new JProperty("connectors",         new JArray("sType2")),
                new JProperty("maxPower_kW",        22.0),
                new JProperty("operative",          true),
                new JProperty("physicalReference",  "A"),
                new JProperty("evseId",             "DE*GEF*E2*1")
            ))));

            return configuration;

        }

        /// <summary>
        /// The station, started - not connected to anybody.
        /// </summary>
        private async Task<ChargingStation> Started(String? Id = StationId)

            => station = await TestStations.Started(TestStations.New(directory, Configuration(Id)), directory);

        /// <summary>
        /// The station, connected to the CSMS with the given version of OCPP
        /// and accepted by it.
        /// </summary>
        private async Task<ChargingStation> Connected(String Version)
        {

            station = TestStations.New(directory, Configuration());

            Assert.That(station.Connections.TryAddConnection(I18NString.Create($"A CSMS of OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{csms!.Port}/cs001"), "CSMS", true, null, null,
                                                             out _, out var error, OCPPVersion: Version),
                        Is.True, error);

            return station = await TestStations.Booted(station, directory);

        }

        /// <summary>
        /// A root made in memory, which no machine knows.
        /// </summary>
        private X509Certificate2 CA(String Name)
        {

            var key     = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={Name}", key, HashAlgorithmName.SHA256);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));

            var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));

            certificates.Add(certificate);

            return certificate;

        }

        /// <summary>
        /// What the CPO's root makes of a signing request: a certificate of the
        /// station key, valid for the given number of days - restricted to
        /// clientAuth where asked to, as a station key's was that was certified
        /// before it only signed.
        /// </summary>
        private X509Certificate2 Issued(String CSR, Int32 Days = 200, Boolean ClientAuth = false)
        {

            var request = CertificateRequest.LoadSigningRequestPem(CSR,
                                                                   HashAlgorithmName.SHA256,
                                                                   CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);

            if (ClientAuth)
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }, false));

            using var caKey = cpoRoot.GetECDsaPrivateKey()!;

            var certificate = request.Create(cpoRoot.SubjectName,
                                             X509SignatureGenerator.CreateForECDsa(caKey),
                                             DateTimeOffset.UtcNow.AddDays(-1),
                                             DateTimeOffset.UtcNow.AddDays(Days),
                                             Guid.NewGuid().ToByteArray());

            certificates.Add(certificate);

            return certificate;

        }

        /// <summary>
        /// The public key a signing request asks a certificate for, as its
        /// SubjectPublicKeyInfo.
        /// </summary>
        private static Byte[] PublicKeyOf(String CSR)

            => CertificateRequest.LoadSigningRequestPem(CSR,
                                                        HashAlgorithmName.SHA256,
                                                        CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions).
                   PublicKey.ExportSubjectPublicKeyInfo();

        /// <summary>
        /// The extended key usages a signing request asks for.
        /// </summary>
        private static String[] ExtendedKeyUsagesOf(String CSR)

            => [.. CertificateRequest.LoadSigningRequestPem(CSR,
                                                            HashAlgorithmName.SHA256,
                                                            CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions).
                   CertificateExtensions.OfType<X509EnhancedKeyUsageExtension>().
                   SelectMany(usages => usages.EnhancedKeyUsages.Cast<Oid>()).
                   Select(usage => usage.Value ?? "")];

        private static Org.BouncyCastle.X509.X509Certificate BouncyCastle(X509Certificate2 Certificate)
            => new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(Certificate.RawData);

        private static Byte[] ANonce()
            => RandomNumberGenerator.GetBytes(StationChallenge.Length);

        /// <summary>
        /// A challenge of the station for an app's nonce, read back from its
        /// bytes as the app reads it.
        /// </summary>
        private StationChallenge AChallenge(Byte[]? Nonce = null)
        {

            Nonce ??= ANonce();

            Assert.That(station!.TryIssueStationChallenge(Nonce, out var signed, out var error), Is.True, error);
            Assert.That(StationChallenge.TryParse(signed!.Bytes, out var read, out error),       Is.True, error);
            Assert.That(read!.Answers(Nonce),                                                      Is.True, "the challenge does not answer the app's nonce");

            return read;

        }

        /// <summary>
        /// The SignCertificate requests the CSMS was sent so far: their CSR,
        /// and the type they say, where they say one.
        /// </summary>
        private (String CSR, String? Type)[] SigningRequests

            => [.. csms!.Requests("SignCertificate").Select(request => (request[3]!["csr"]!.Value<String>()!,
                                                                        request[3]!["certificateType"]?.Value<String>()))];

        private static async Task Until(Func<Boolean> Condition, String What, Func<String>? Otherwise = null)
        {
            var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
            while (!Condition())
            {
                if (DateTimeOffset.UtcNow > until)
                    Assert.Fail($"{What} did not happen within 30 s.{(Otherwise is not null ? " " + Otherwise() : "")}");
                await Task.Delay(20);
            }
        }

        private String WhatHappened
            => $"The CSMS was sent: {String.Join(", ", csms!.Requests("BootNotification").Length + " BootNotification(s)", csms.Requests("SignCertificate").Length + " SignCertificate(s)")}; " +
               $"the station key: {station?.StationKeyJSON().ToString(Formatting.None)}; " +
               $"the log: {String.Join(" | ", station?.Log.Recent(500).Select(entry => entry.Message).Where(message => message.Contains("station key") || message.Contains("SignCertificate") || message.Contains("CSMS")) ?? [])}";

        #endregion


        #region WithoutAStationId_NoChallengeIsSigned_AndNoKeyIsMade()

        /// <summary>
        /// A station without an id in the roaming networks signs no challenge,
        /// and makes no key for one; the page says why.
        /// </summary>
        [Test]
        public async Task WithoutAStationId_NoChallengeIsSigned_AndNoKeyIsMade()
        {

            var started = await Started(Id: null);

            Assert.Multiple(() => {
                Assert.That(started.TryIssueStationChallenge(ANonce(), out var signed, out var error), Is.False);
                Assert.That(signed,                                                                     Is.Null);
                Assert.That(error,                                                                      Does.Contain("stationId"));
                Assert.That(started.StationKey,                                                         Is.Null, "a key was made for nothing");
                Assert.That(started.StationKeyJSON()["warning"]?.Value<String>(),                      Does.Contain("stationId"));
            });

        }

        #endregion

        #region WithoutACertificate_TheChallengeIsSignedAllTheSame_WithTheSHA256OfItsPublicKey()

        /// <summary>
        /// The first challenge makes the key. Without a certificate it is
        /// signed all the same: without "x5chain", with the SHA-256 of the
        /// public key as its key identifier - which the app can check against
        /// the key shown on the Tickets page -, and the page warns that the
        /// key is not certified. A second challenge is signed with the same
        /// key.
        /// </summary>
        [Test]
        public async Task WithoutACertificate_TheChallengeIsSignedAllTheSame_WithTheSHA256OfItsPublicKey()
        {

            var started    = await Started();

            Assert.That(started.StationKey, Is.Null, "a key was there before it was needed");

            var nonce      = ANonce();
            var challenge  = AChallenge(nonce);
            var key        = started.StationKey;

            Assert.That(key, Is.Not.Null, "the challenge made no key");

            using var publicKey = ECDsa.Create();
            publicKey.ImportFromPem(key!.PublicKey);

            var spki       = publicKey.ExportSubjectPublicKeyInfo();
            var shown      = started.StationKeyJSON();

            Assert.Multiple(() => {

                Assert.That(challenge.Station,                                   Is.EqualTo(StationId));
                Assert.That(challenge.EVSEs,                                     Is.EqualTo(new[] { "DE*GEF*E2*1" }));
                Assert.That(challenge.Nonce,                                     Is.EqualTo(nonce));
                Assert.That(challenge.CertificateChain,                          Is.Null, "an uncertified key sent a chain");
                Assert.That(challenge.KeyIdentifier,                             Is.EqualTo(SHA256.HashData(spki)));
                Assert.That(challenge.IsSignedBy(PublicKeyFactory.CreateKey(spki)), Is.True, "not signed by the key shown");
                Assert.That(challenge.IsSignedFor([ BouncyCastle(cpoRoot) ], out _, out _), Is.False, "an uncertified key counted as the CPO's");

                Assert.That(key.Fingerprint,                                     Is.EqualTo(Convert.ToHexString(SHA256.HashData(spki))).IgnoreCase);
                Assert.That(key.IsCertified,                                     Is.False);
                Assert.That(shown["certified"]?.Value<Boolean>(),                Is.False);
                Assert.That(shown["warning"]?.Value<String>(),                   Does.Contain("not certified"));

            });

            var again = AChallenge();

            Assert.Multiple(() => {
                Assert.That(again.KeyIdentifier,          Is.EqualTo(challenge.KeyIdentifier), "a second challenge made another key");
                Assert.That(started.StationKey?.KeyId,    Is.EqualTo(key.KeyId));
                Assert.That(again.Challenge,              Is.Not.EqualTo(challenge.Challenge), "a challenge was given out twice");
            });

        }

        #endregion

        #region OverOCPP21_TheKeyIsCertifiedOnceACSMSAcceptedTheStation_AndTheChallengeCarriesItsChain()

        /// <summary>
        /// A station that starts charges on tickets makes its key once a CSMS
        /// of OCPP 2.1 accepted it, and sends its CSR in SignCertificate of the
        /// type ChargingTicketCertificate. CertificateSigned of that type brings
        /// the certificate: accepted, and the challenge is signed with its chain
        /// - which leads to the CPO's root, and to no other. A certificate of
        /// that type for no key of the station is rejected.
        /// </summary>
        [Test]
        public async Task OverOCPP21_TheKeyIsCertifiedOnceACSMSAcceptedTheStation_AndTheChallengeCarriesItsChain()
        {

            var connected = await Connected("2.1");

            await Until(() => SigningRequests.Length > 0, "Asking for the certificate of the station key", () => WhatHappened);

            var (csr, type) = SigningRequests[0];
            var key         = connected.StationKey;

            Assert.Multiple(() => {
                Assert.That(ExtendedKeyUsagesOf(csr),                 Is.Empty, "the station key asks for a purpose its certificate would be restricted to");
                Assert.That(type,                                     Is.EqualTo("ChargingTicketCertificate"));
                Assert.That(key,                                      Is.Not.Null);
                Assert.That(key?.IsCertified,                         Is.False);
                Assert.That(connected.StationKeyJSON()["askedOver"]?.Value<String>(), Is.EqualTo("OCPP 2.1"));
            });

            using (var someoneElses = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {

                var stranger  = Issued(new CertificateRequest("CN=Somebody else", someoneElses, HashAlgorithmName.SHA256).CreateSigningRequestPem());
                var refused   = await csms!.Ask("CertificateSigned", new JObject(new JProperty("certificateChain", stranger.ExportCertificatePem()),
                                                                                 new JProperty("certificateType",  "ChargingTicketCertificate")));

                Assert.That(refused["status"]?.Value<String>(), Is.EqualTo("Rejected"), "a certificate for no key of the station was taken");

            }

            var certificate = Issued(csr);
            var answer      = await csms!.Ask("CertificateSigned", new JObject(new JProperty("certificateChain", certificate.ExportCertificatePem()),
                                                                              new JProperty("certificateType",  "ChargingTicketCertificate")));

            Assert.That(answer["status"]?.Value<String>(), Is.EqualTo("Accepted"), answer.ToString());

            var certified = connected.StationKey;
            var challenge = AChallenge();

            Assert.Multiple(() => {

                Assert.That(certified?.IsCertified,                    Is.True);
                Assert.That(certified?.Fingerprint,                    Is.EqualTo(key!.Fingerprint), "another key was certified");
                Assert.That(connected.StationKeyJSON()["warning"]?.Type, Is.EqualTo(JTokenType.Null));
                Assert.That(connected.StationKeyJSON()["issuer"]?.Value<String>(), Does.Contain("The CPO's root"));

                Assert.That(challenge.CertificateChain,                Is.Not.Null, "the certified key sent no chain");
                Assert.That(challenge.KeyIdentifier,                   Is.Null, "a key identifier beside the chain");
                Assert.That(challenge.IsSignedFor([ BouncyCastle(cpoRoot) ],   out var signer, out var error), Is.True, error);
                Assert.That(signer?.GetEncoded(),                      Is.EqualTo(certificate.RawData), "signed with another certificate");
                Assert.That(challenge.IsSignedFor([ BouncyCastle(otherRoot) ], out _, out _),                  Is.False, "another CPO's root was taken");

            });

        }

        #endregion

        #region ATrigger_AsksAgainForTheSameKey_AndANewCertificateReplacesTheOld()

        /// <summary>
        /// TriggerMessage of SignChargingTicketCertificate is accepted, and the
        /// certificate is asked for again - of the key that has one, which
        /// stays. The certificate that comes is the station key's from then
        /// on, and the challenge carries it.
        /// </summary>
        [Test]
        public async Task ATrigger_AsksAgainForTheSameKey_AndANewCertificateReplacesTheOld()
        {

            var connected = await Connected("2.1");

            await Until(() => SigningRequests.Length > 0, "Asking for the certificate of the station key", () => WhatHappened);

            var first     = Issued(SigningRequests[0].CSR, Days: 40);

            Assert.That((await csms!.Ask("CertificateSigned", new JObject(new JProperty("certificateChain", first.ExportCertificatePem()),
                                                                         new JProperty("certificateType",  "ChargingTicketCertificate"))))["status"]?.Value<String>(),
                        Is.EqualTo("Accepted"));

            var triggered = await csms.Ask("TriggerMessage", new JObject(new JProperty("requestedMessage", "SignChargingTicketCertificate")));

            Assert.That(triggered["status"]?.Value<String>(), Is.EqualTo("Accepted"), triggered.ToString());

            await Until(() => SigningRequests.Length > 1, "Asking again on the trigger", () => WhatHappened);

            var (csr, type) = SigningRequests[1];

            Assert.Multiple(() => {
                Assert.That(type,              Is.EqualTo("ChargingTicketCertificate"));
                Assert.That(PublicKeyOf(csr),  Is.EqualTo(PublicKeyOf(SigningRequests[0].CSR)), "the trigger made a new key");
            });

            var second    = Issued(csr, Days: 300);

            Assert.That((await csms.Ask("CertificateSigned", new JObject(new JProperty("certificateChain", second.ExportCertificatePem()),
                                                                        new JProperty("certificateType",  "ChargingTicketCertificate"))))["status"]?.Value<String>(),
                        Is.EqualTo("Accepted"));

            await Until(() => connected.StationKey?.NotAfter > DateTimeOffset.UtcNow.AddDays(100), "Taking the new certificate", () => WhatHappened);

            var challenge = AChallenge();

            Assert.Multiple(() => {
                Assert.That(challenge.IsSignedFor([ BouncyCastle(cpoRoot) ], out var signer, out var error), Is.True, error);
                Assert.That(signer?.GetEncoded(), Is.EqualTo(second.RawData), "signed with the old certificate's chain");
            });

        }

        #endregion

        #region ACertificateThatNamesAPurpose_IsAskedForAgain_ForTheSameKey()

        /// <summary>
        /// A station key certified before it only signed - its certificate
        /// names clientAuth, which an app refuses - is asked a certificate for
        /// again, for the same key and without a purpose, once a CSMS accepts
        /// the station; the page warns until then. The certificate that comes
        /// is the station key's from then on, although the old one runs
        /// longer, and the challenge carries it.
        /// </summary>
        [Test]
        public async Task ACertificateThatNamesAPurpose_IsAskedForAgain_ForTheSameKey()
        {

            var connected = await Connected("2.1");

            await Until(() => SigningRequests.Length > 0, "Asking for the certificate of the station key", () => WhatHappened);

            var first     = SigningRequests[0].CSR;
            var old       = Issued(first, Days: 300, ClientAuth: true);

            Assert.That((await csms!.Ask("CertificateSigned", new JObject(new JProperty("certificateChain", old.ExportCertificatePem()),
                                                                         new JProperty("certificateType",  "ChargingTicketCertificate"))))["status"]?.Value<String>(),
                        Is.EqualTo("Accepted"));

            var page      = connected.StationKeyJSON();

            Assert.Multiple(() => {
                Assert.That(connected.StationKey?.IsCertified,                   Is.True);
                Assert.That(page["extendedKeyUsages"]?.Values<String>(),         Is.EqualTo(new[] { "clientAuth" }));
                Assert.That(page["warning"]?.Value<String>(),                    Does.Contain("clientAuth").And.Contain("asked for again"));
                Assert.That(AChallenge().IsSignedFor([ BouncyCastle(cpoRoot) ], out _, out _), Is.False, "an app took a certificate restricted to clientAuth");
                Assert.That(SigningRequests,                                     Has.Length.EqualTo(1), "asked again before a CSMS accepted the station again");
            });

            await connected.DisposeAsync();
            station = null;

            var again     = station = await TestStations.Booted(TestStations.New(directory), directory);

            await Until(() => SigningRequests.Length > 1, "Asking again for the certificate that names clientAuth", () => WhatHappened);

            var (csr, type) = SigningRequests[1];

            Assert.Multiple(() => {
                Assert.That(type,                     Is.EqualTo("ChargingTicketCertificate"));
                Assert.That(PublicKeyOf(csr),         Is.EqualTo(PublicKeyOf(first)), "a new key was made");
                Assert.That(ExtendedKeyUsagesOf(csr), Is.Empty, "asked for a purpose again");
            });

            var renewed   = Issued(csr, Days: 100);

            Assert.That((await csms.Ask("CertificateSigned", new JObject(new JProperty("certificateChain", renewed.ExportCertificatePem()),
                                                                        new JProperty("certificateType",  "ChargingTicketCertificate"))))["status"]?.Value<String>(),
                        Is.EqualTo("Accepted"));

            await Until(() => again.StationKeyJSON()["warning"]?.Type == JTokenType.Null, "Taking the certificate without a purpose", () => WhatHappened);

            var challenge = AChallenge();

            Assert.Multiple(() => {
                Assert.That(again.StationKeyJSON()["extendedKeyUsages"]?.Values<String>(), Is.Empty);
                Assert.That(challenge.IsSignedFor([ BouncyCastle(cpoRoot) ], out var signer, out var error), Is.True, error);
                Assert.That(signer?.GetEncoded(), Is.EqualTo(renewed.RawData), "signed with the certificate that names clientAuth");
            });

        }

        #endregion

        #region ANewKey_IsMadeOnlyOnRequest_AndItsCertificateAskedFor()

        /// <summary>
        /// A new key, asked for on the page or at the console: the key before
        /// is switched off - its challenge no longer signed with it -, the new
        /// one signs without a certificate, and its certificate is asked for.
        /// The console shows the key and its warning.
        /// </summary>
        [Test]
        public async Task ANewKey_IsMadeOnlyOnRequest_AndItsCertificateAskedFor()
        {

            var connected = await Connected("2.1");

            await Until(() => SigningRequests.Length > 0, "Asking for the certificate of the station key", () => WhatHappened);

            var certificate = Issued(SigningRequests[0].CSR);

            Assert.That((await csms!.Ask("CertificateSigned", new JObject(new JProperty("certificateChain", certificate.ExportCertificatePem()),
                                                                         new JProperty("certificateType",  "ChargingTicketCertificate"))))["status"]?.Value<String>(),
                        Is.EqualTo("Accepted"));

            var before      = connected.StationKey!;

            Task<String[]> Tickets(params String[] Arguments)
                => new TicketsCommand(new StationCLI(connected)).Execute([ TicketsCommand.CommandName, .. Arguments ], CancellationToken.None);

            var shown       = await Tickets("key");

            Assert.Multiple(() => {
                Assert.That(shown, Has.Some.StartsWith($"station key: {before.KeyId}"));
                Assert.That(shown, Has.Some.StartsWith("certified:   by "));
                Assert.That(shown, Has.None.StartsWith("warning:"));
            });

            var made        = await Tickets("key", "new");

            await Until(() => SigningRequests.Length > 1, "Asking for the certificate of the new key", () => WhatHappened);

            var after       = connected.StationKey!;
            var challenge   = AChallenge();

            Assert.Multiple(() => {

                Assert.That(made[0],                         Does.Contain("new station key"));
                Assert.That(made,                            Has.Some.StartsWith("warning:     The station key is not certified"));

                Assert.That(after.Fingerprint,               Is.Not.EqualTo(before.Fingerprint), "no new key was made");
                Assert.That(after.IsCertified,               Is.False, "the new key took the old one's certificate");
                Assert.That(PublicKeyOf(SigningRequests[1].CSR), Is.Not.EqualTo(PublicKeyOf(SigningRequests[0].CSR)));

                Assert.That(challenge.CertificateChain,      Is.Null, "signed with the old key's chain");
                Assert.That(Convert.ToHexString(challenge.KeyIdentifier ?? []), Is.EqualTo(after.Fingerprint).IgnoreCase);

            });

        }

        #endregion

        #region OverOCPP16_TheSecurityExtensionCertifiesTheKey()

        /// <summary>
        /// Over OCPP 1.6 the station key is certified through the security
        /// extension: SignCertificate with its CSR once the CSMS accepted the
        /// station, CertificateSigned with its certificate, accepted - and one
        /// for no key of the station rejected -, and ExtendedTriggerMessage of
        /// SignChargePointCertificate asks again, for the same key.
        /// </summary>
        [Test]
        public async Task OverOCPP16_TheSecurityExtensionCertifiesTheKey()
        {

            var connected = await Connected("1.6");

            await Until(() => SigningRequests.Length > 0, "Asking for the certificate of the station key", () => WhatHappened);

            var (csr, type) = SigningRequests[0];

            Assert.Multiple(() => {
                Assert.That(type,                                                     Is.EqualTo("ChargingTicketCertificate"), "without a type it asks for the charge point's own certificate");
                Assert.That(connected.StationKeyJSON()["askedOver"]?.Value<String>(), Is.EqualTo("OCPP 1.6"));
            });

            using (var someoneElses = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {

                var stranger  = Issued(new CertificateRequest("CN=Somebody else", someoneElses, HashAlgorithmName.SHA256).CreateSigningRequestPem());
                var refused   = await csms!.Ask("CertificateSigned", new JObject(new JProperty("certificateChain", stranger.ExportCertificatePem())));

                Assert.That(refused["status"]?.Value<String>(), Is.EqualTo("Rejected"), "a certificate for no key of the station was taken");

            }

            var certificate = Issued(csr);
            var answer      = await csms!.Ask("CertificateSigned", new JObject(new JProperty("certificateChain", certificate.ExportCertificatePem()),
                                                                              new JProperty("certificateType",  "ChargingTicketCertificate")));

            Assert.That(answer["status"]?.Value<String>(), Is.EqualTo("Accepted"), answer.ToString());

            Assert.Multiple(() => {
                Assert.That(connected.StationKey?.IsCertified, Is.True);
                Assert.That(AChallenge().IsSignedFor([ BouncyCastle(cpoRoot) ], out _, out var error), Is.True, error);
            });

            var triggered   = await csms.Ask("ExtendedTriggerMessage", new JObject(new JProperty("requestedMessage", "SignChargePointCertificate")));

            Assert.That(triggered["status"]?.Value<String>(), Is.EqualTo("Accepted"), triggered.ToString());

            await Until(() => SigningRequests.Length > 1, "Asking again on the trigger", () => WhatHappened);

            Assert.That(PublicKeyOf(SigningRequests[1].CSR), Is.EqualTo(PublicKeyOf(csr)), "the trigger made a new key");

        }

        #endregion

    }

}
