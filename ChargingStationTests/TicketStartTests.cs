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

using System.Diagnostics;
using System.Security.Cryptography;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP.ChargingTickets;

using cloud.charging.open.ChargingStation.Kiosk;
using cloud.charging.open.ChargingStation.Tickets;

using URL           = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;
using CSMS          = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;
using MovableClock  = cloud.charging.open.ChargingStation.Tests.KioskTests.MovableClock;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A charge started on a charging ticket a phone hands over at the station
    /// (white paper "Charging Tickets", sections 10.5 to 10.11): the challenge
    /// given first, good once and for a minute; the station deciding by
    /// itself, online or not, and telling its CSMS so; the evidence with the
    /// start; one ticket, one charge, over a restart too; and the limits held -
    /// the power as a cap, the energy and the time ending the charge.
    /// </summary>
    /// <remarks>
    /// The station is of DE*GEF, with two EVSEs of 22 kW, and takes at most
    /// 11 kW of DE*GDF's tickets. Its clock is one a test can move: a charge
    /// that has to run for half an hour does so in a moment.
    /// </remarks>
    [TestFixture]
    public class TicketStartTests : AChargingStationTests
    {

        #region Data

        private const           String          EMSP    = "DE*GDF";
        private const           String          EVSE1   = "DE*GEF*E2*1";
        private const           String          EVSE2   = "DE*GEF*E2*2";

        private static readonly SecureRandom    random  = new ();
        private static          Int64           serial  = 1;

        private MovableClock    clock   = new (DateTimeOffset.UtcNow);
        private Issuer          issuer  = null!;

        #endregion

        #region Configuration / Clock

        protected override JObject Configuration
        {
            get
            {

                var configuration = TestStations.Offline;

                configuration.Add(new JProperty("operator", new JObject(
                    new JProperty("name",     "GraphDefined"),
                    new JProperty("partyId",  "DE*GEF"),
                    new JProperty("country",  "DE")
                )));

                configuration.Add(new JProperty("evses", new JArray(
                    EVSE(1, EVSE1),
                    EVSE(2, EVSE2)
                )));

                configuration.Add(new JProperty("tickets", new JObject(
                    new JProperty("limits", new JObject(
                        new JProperty(EMSP, new JObject(new JProperty("kW", 11)))
                    ))
                )));

                return configuration;

            }
        }

        private static JObject EVSE(Int32    Id,
                                    String?  EVSEId)
        {

            var evse = new JObject(
                           new JProperty("id",                 Id),
                           new JProperty("connectors",         new JArray("sType2")),
                           new JProperty("maxPower_kW",        22.0),
                           new JProperty("operative",          true),
                           new JProperty("physicalReference",  $"{(Char) ('A' + Id - 1)}")
                       );

            if (EVSEId is not null)
                evse["evseId"] = EVSEId;

            return evse;

        }

        /// <summary>
        /// A clock of its own for every test, at the real now: one a test
        /// moved does not move the next.
        /// </summary>
        protected override TimeProvider? Clock
            => clock = new MovableClock(DateTimeOffset.UtcNow);

        #endregion


        #region (private) Issuer / Ticket / MakeIssuer() / MakeTicket(...) / StartOf(...) / SignedList(...)

        private sealed record Issuer(AsymmetricKeyParameter  PrivateKey,
                                     String                  PEM,
                                     String                  KeyIdHex);

        private sealed record Ticket(Byte[]                  Bytes,
                                     ChargingTicket          Payload,
                                     AsymmetricKeyParameter  Key)
        {
            public String IdToken
                => OfflineTicketCheck.IdTokenOf(Payload.Id);
        }

        /// <summary>
        /// A ticket issuer of DE*GDF, of ES256.
        /// </summary>
        private static Issuer MakeIssuer()
        {

            var generator     = new ECKeyPairGenerator("EC");
            generator.Init(new ECKeyGenerationParameters(SecObjectIdentifiers.SecP256r1, random));
            var pair          = generator.GenerateKeyPair();

            var name          = new X509Name($"CN=Ticket issuer of {EMSP}");
            var generator509  = new X509V3CertificateGenerator();
            generator509.SetSerialNumber          (BigInteger.ValueOf(Interlocked.Increment(ref serial)));
            generator509.SetIssuerDN              (name);
            generator509.SetSubjectDN             (name);
            generator509.SetNotBefore             (DateTime.UtcNow.AddDays(-1));
            generator509.SetNotAfter              (DateTime.UtcNow.AddYears(1));
            generator509.SetSubjectPublicKeyInfo  (SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(pair.Public));

            var der           = generator509.Generate(new Asn1SignatureFactory("SHA256WITHECDSA", pair.Private, random)).GetEncoded();

            return new Issuer(pair.Private,
                              "-----BEGIN CERTIFICATE-----\n" +
                              Convert.ToBase64String(der, Base64FormattingOptions.InsertLineBreaks) +
                              "\n-----END CERTIFICATE-----\n",
                              Convert.ToHexString(SHA256.HashData(der)));

        }

        /// <summary>
        /// A ticket of DE*GDF as it issues one: its own key of ES256, signed by
        /// it and by the issuer; good from an hour ago for a week.
        /// </summary>
        private Ticket MakeTicket(Decimal?  KW       = null,
                                  UInt32?   Minutes  = 120,
                                  Decimal?  KWh      = 20)
        {

            var generator  = new ECKeyPairGenerator("EC");
            generator.Init(new ECKeyGenerationParameters(SecObjectIdentifiers.SecP256r1, random));
            var pair       = generator.GenerateKeyPair();

            var payload    = new ChargingTicket(Id:          RandomNumberGenerator.GetBytes(16),
                                                EMSP:        EMSP,
                                                Key:         COSEKey.From((ECPrivateKeyParameters) pair.Private).ToPublicCOSEKey(),
                                                NotBefore:   WholeSeconds(clock.Now.AddHours(-1)),
                                                NotAfter:    WholeSeconds(clock.Now.AddDays(7)),
                                                MaxKW:       KW,
                                                MaxMinutes:  Minutes,
                                                MaxKWh:      KWh,
                                                Version:     3);

            var message    = COSESign.Sign(payload.Encode(),
                                           pair.Private,
                                           ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, ChargingTicket.TicketKeyId),
                                           BodyProtectedHeader: ChargingTicket.BodyHeader).
                                      AddSignature(issuer.PrivateKey,
                                                   ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, Convert.FromHexString(issuer.KeyIdHex)));

            return new Ticket(message.ToByteArray(), payload, pair.Private);

        }

        /// <summary>
        /// A start request of version 2 for the given ticket at the given EVSE,
        /// with the given challenge, signed by the ticket's key.
        /// </summary>
        private Byte[] StartOf(Ticket  Ticket,
                               Byte[]  Challenge,
                               String  EVSE = EVSE1)

            => COSESign.Sign(CBORValue.FromMap([
                                 new ("typ",        TicketRequest.StartType),
                                 new ("v",          2L),
                                 new ("ticket",     SHA256.HashData(Ticket.Bytes)),
                                 new ("evse",       EVSE),
                                 new ("at",         clock.Now.ToUnixTimeSeconds()),
                                 new ("nonce",      RandomNumberGenerator.GetBytes(16)),
                                 new ("challenge",  Challenge)
                             ]).ToByteArray(),
                             Ticket.Key,
                             ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, ChargingTicket.TicketKeyId),
                             BodyProtectedHeader: new COSEHeaders((COSEHeaderLabel.ContentType, CBORValue.FromText(TicketRequest.StartContentType)))).ToByteArray();

        /// <summary>
        /// A status list of DE*GDF, signed by the issuer at the given time,
        /// believed for a day from then.
        /// </summary>
        private Byte[] SignedList(DateTimeOffset IssuedAt)

            => COSESign.Sign(new TicketStatusList(EMSP, IssuedAt, IssuedAt.AddDays(1), TicketStatusList.Sorted([])).Encode(),
                             issuer.PrivateKey,
                             ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, Convert.FromHexString(issuer.KeyIdHex)),
                             BodyProtectedHeader: new COSEHeaders((COSEHeaderLabel.ContentType, CBORValue.FromText(TicketStatusList.ContentType)))).ToByteArray();

        private static DateTimeOffset WholeSeconds(DateTimeOffset Time)
            => DateTimeOffset.FromUnixTimeSeconds(Time.ToUnixTimeSeconds());

        #endregion

        #region (private) HoldTickets(Station) / Start(...) / Answer(...)

        /// <summary>
        /// Give the station the issuer of DE*GDF and its status list, signed an
        /// hour ago - as SetTicketIssuers and SetTicketStatus do.
        /// </summary>
        private void HoldTickets(ChargingStation Station)
        {

            Assert.That(Station.TrySetTicketIssuers(EMSP, [ ("ES256", issuer.KeyIdHex, issuer.PEM) ], out _, out var error),
                        Is.True, error);

            Assert.That(Station.TryTakeTicketStatus(EMSP, SignedList(WholeSeconds(clock.Now.AddHours(-1))), out _, out error),
                        Is.True, error);

        }

        /// <summary>
        /// Hand the given ticket over at the given EVSE, with a challenge just
        /// given.
        /// </summary>
        private TicketStart Start(Ticket            Ticket,
                                  String            EVSE     = EVSE1,
                                  ChargingStation?  At       = null)
        {
            var station    = At ?? Station;
            var challenge  = station.IssueTicketChallenge();
            return station.TryStartOnTicket(challenge.Value, Ticket.Bytes, StartOf(Ticket, challenge.Value, EVSE));
        }

        private static Byte[] Answer(Boolean         Started,
                                     TicketRefusal?  Reason   = null)

            => (Started
                    ? CBORValue.FromMap([ new ("started", true) ])
                    : CBORValue.FromMap([ new ("started", false), new ("reason", Reason!.Value.ToString()) ])
               ).ToByteArray();

        private static void IsRefused(TicketStart Start, TicketRefusal Reason, String What)
        {
            Assert.That(Start.Started,     Is.False,           $"{What}: {Start}");
            Assert.That(Start.Reason,      Is.EqualTo(Reason), $"{What}: {Start}");
            Assert.That(Start.ToAnswer(),  Is.EqualTo(Answer(false, Reason)));
        }

        #endregion

        #region (private) Registered(CSMS, Version) / Connected(CSMS, Version) / Sent(CSMS, Action, Count) / Within(Condition)

        private void Connected(CSMS    CSMS,
                               String  Version)
        {

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create($"A CSMS of OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{CSMS.Port}/cs001"), "CSMS", true, null, null,
                                                             out _, out var error, OCPPVersion: Version),
                        Is.True, error);

            _ = Station.SendBootNotifications();

        }

        private async Task Registered(CSMS    CSMS,
                                      String  Version)
        {

            Connected(CSMS, Version);

            Assert.That(await Within(() => Station.RegistrationJSON()[Version]?["state"]?.Value<String>() == "Accepted"), Is.True,
                        $"the station did not register: {Station.RegistrationJSON().ToString(Formatting.None)}");

        }

        /// <summary>
        /// The payloads of the requests of the given action the CSMS was sent,
        /// once there are as many as given.
        /// </summary>
        private static async Task<JObject[]> Sent(CSMS    CSMS,
                                                  String  Action,
                                                  Int32   Count)
        {

            await Within(() => CSMS.Requests(Action).Length >= Count);

            var sent = CSMS.Requests(Action).Select(request => (JObject) request[3]).ToArray();

            Assert.That(sent, Has.Length.EqualTo(Count), $"the CSMS was not sent {Count} {Action}(s): {String.Join(", ", sent.Select(payload => payload.ToString(Formatting.None)))}");

            return sent;

        }

        private static async Task<Boolean> Within(Func<Boolean> Condition)
        {

            var watch = Stopwatch.StartNew();

            while (!Condition())
            {

                if (watch.Elapsed > TalkingToTheCSMSTests.Patience)
                    return false;

                await Task.Delay(20);

            }

            return true;

        }

        #endregion


        #region Online_ATicketStarts_AndTheCSMSIsToldWithTheEvidence()

        /// <summary>
        /// The station reaches its CSMS, and decides by itself all the same: a
        /// charge starts on the ticket, shows as any other, and the CSMS is
        /// told of it - "offline" false, the token of the type ChargingTicket
        /// naming its EMSP, the limits as the transaction's, and the ticket,
        /// the start request and the challenge as the evidence.
        /// </summary>
        [Test]
        public async Task Online_ATicketStarts_AndTheCSMSIsToldWithTheEvidence()
        {

            await using var csms = new CSMS();
            await Registered(csms, "2.1");

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket     = MakeTicket(KW: 50, Minutes: 120, KWh: 20);
            var challenge  = Station.IssueTicketChallenge();
            var request    = StartOf(ticket, challenge.Value);
            var started    = Station.TryStartOnTicket(challenge.Value, ticket.Bytes, request);

            Assert.That(started.Started,     Is.True, started.ToString());
            Assert.That(started.ToAnswer(),  Is.EqualTo(Answer(true)));

            var now        = Station.EVSEsNow().Single(evse => evse.EVSE.Id == 1);
            var status     = Station.EVSEsStatusJSON().ToString(Formatting.None);
            var started21  = (await Sent(csms, "TransactionEvent", 1)).Single();
            var idToken    = started21["idToken"]!;
            var info       = idToken["additionalInfo"]?.Single();
            var limit      = started21["transactionInfo"]?["transactionLimit"];
            var evidence   = started21["customData"];

            Assert.Multiple(() => {

                Assert.That(started.EVSE,                                    Is.EqualTo((Byte) 1));
                Assert.That(started.Limits,                                  Is.EqualTo(new StationTicketLimits(11, 120, 20)), "not narrowed to the operator's 11 kW");
                Assert.That(started.TransactionId,                           Is.Not.Null);

                Assert.That(now.Session?.Method,                             Is.EqualTo(AuthorizationMethod.ChargingTicket));
                Assert.That(now.Session?.TokenUID,                           Is.EqualTo(ticket.IdToken));
                Assert.That(status,                                          Does.Contain("\"method\":\"ChargingTicket\""), "the EVSEs' status does not show the session");

                Assert.That(started21.Value<String>("eventType"),             Is.EqualTo("Started"));
                Assert.That(started21.Value<Boolean?>("offline"),             Is.False);
                Assert.That(idToken.Value<String>("idToken"),                 Is.EqualTo(ticket.IdToken));
                Assert.That(idToken.Value<String>("type"),                    Is.EqualTo("ChargingTicket"));
                Assert.That(info?.Value<String>("additionalIdToken"),         Is.EqualTo(EMSP));
                Assert.That(info?.Value<String>("type"),                      Is.EqualTo(ChargingStation.TicketEMSPInfoType));
                Assert.That(limit?.Value<Decimal>("maxEnergy"),               Is.EqualTo(20000m), "maxEnergy is in Wh");
                Assert.That(limit?.Value<Int32>("maxTime"),                   Is.EqualTo(7200),   "maxTime is in seconds");

                Assert.That(evidence?.Value<String>("vendorId"),              Is.EqualTo("GraphDefined"));
                Assert.That(evidence?.Value<String>("ticket"),                Is.EqualTo(Convert.ToBase64String(ticket.Bytes)));
                Assert.That(evidence?.Value<String>("startRequest"),          Is.EqualTo(Convert.ToBase64String(request)));
                Assert.That(evidence?.Value<String>("challenge"),             Is.EqualTo(Convert.ToBase64String(challenge.Value)));
                Assert.That(evidence?["limits"]?.Value<Decimal>("kW"),        Is.EqualTo(11m));

                Assert.That(Station.WasStartedOn(ticket.Payload.Id),          Is.True, "the ticket is not written down as started on");

            });

        }

        #endregion

        #region Offline_ATicketStarts_AndTheCSMSIsToldOfflineOnceItAccepted()

        /// <summary>
        /// The station's CSMS has not accepted it: a ticket starts all the
        /// same, and once the CSMS accepts the station it is told of the start
        /// with "offline" true - and still with the evidence.
        /// </summary>
        [Test]
        public async Task Offline_ATicketStarts_AndTheCSMSIsToldOfflineOnceItAccepted()
        {

            await using var csms  = new CSMS();
            csms.BootStatus       = "Pending";
            csms.BootInterval     = 1;

            Connected(csms, "2.1");

            Assert.That(await Within(() => csms.Requests("BootNotification").Length > 0), Is.True, "the station did not ask to be registered");

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket   = MakeTicket();
            var started  = Start(ticket);

            Assert.That(started.Started, Is.True, started.ToString());

            await Task.Delay(TimeSpan.FromSeconds(1));

            Assert.That(csms.Requests("TransactionEvent"), Is.Empty, "the station told a CSMS that had not accepted it");

            csms.BootStatus = "Accepted";

            var told = (await Sent(csms, "TransactionEvent", 1)).Single();

            Assert.Multiple(() => {
                Assert.That(told.Value<String>("eventType"),                Is.EqualTo("Started"));
                Assert.That(told.Value<Boolean?>("offline"),                Is.True, "the start was not told as offline");
                Assert.That(told["idToken"]?.Value<String>("type"),         Is.EqualTo("ChargingTicket"));
                Assert.That(told["customData"]?.Value<String>("ticket"),    Is.EqualTo(Convert.ToBase64String(ticket.Bytes)));
                Assert.That(Station.Transactions.All.Single().Offline,      Is.True);
            });

        }

        #endregion

        #region OCPP16_TheIdTagIsTheEMSPAndTheWholeId_AndTheTimeLimitEndsItAsOther()

        /// <summary>
        /// Under OCPP 1.6 the StartTransaction names the ticket by its EMSP and
        /// the whole of its id, "DE*GDF*" and 32 hexadecimal characters in
        /// lower case - 39 characters, beyond the CiString20 on purpose (Achim,
        /// 2026-12-07) -, and carries the evidence in its customData, as the
        /// TransactionEvent of OCPP 2.1 does (Achim, 2026-12-11); the time
        /// limit ends the charge, which 1.6 has no reason for: "Other".
        /// </summary>
        [Test]
        public async Task OCPP16_TheIdTagIsTheEMSPAndTheWholeId_AndTheTimeLimitEndsItAsOther()
        {

            await using var csms = new CSMS();
            await Registered(csms, "1.6");

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket     = MakeTicket(Minutes: 30, KWh: 100);
            var challenge  = Station.IssueTicketChallenge();
            var request    = StartOf(ticket, challenge.Value);
            var started    = Station.TryStartOnTicket(challenge.Value, ticket.Bytes, request);

            Assert.That(started.Started, Is.True, started.ToString());

            var start      = (await Sent(csms, "StartTransaction", 1)).Single();
            var evidence   = start["customData"];

            Assert.Multiple(() => {
                Assert.That(start.Value<String>("idTag"),                   Is.EqualTo($"{started.Decision!.Ticket!.EMSP}*{started.Decision.IdToken}"));
                Assert.That(start.Value<String>("idTag"),                   Does.Match("^[A-Z]{2}\\*[A-Z0-9]{3}\\*[0-9a-f]{32}$"));
                Assert.That(start.Value<String>("idTag"),                   Has.Length.EqualTo(39));
                Assert.That(evidence?.Value<String>("vendorId"),            Is.EqualTo("GraphDefined"));
                Assert.That(evidence?.Value<String>("ticket"),              Is.EqualTo(Convert.ToBase64String(ticket.Bytes)));
                Assert.That(evidence?.Value<String>("startRequest"),        Is.EqualTo(Convert.ToBase64String(request)));
                Assert.That(evidence?.Value<String>("challenge"),           Is.EqualTo(Convert.ToBase64String(challenge.Value)));
                Assert.That(evidence?["limits"]?.Value<Int32>("minutes"),   Is.EqualTo(30));
            });

            clock.Now += TimeSpan.FromMinutes(31);

            var stop     = (await Sent(csms, "StopTransaction", 1)).Single();

            Assert.Multiple(() => {
                Assert.That(stop.Value<String>("reason"),                    Is.EqualTo("Other"));
                Assert.That(Station.EVSEsNow().Single(evse => evse.EVSE.Id == 1).Session, Is.Null, "the charge still runs");
            });

            // Said after the end was told, a moment later.
            Assert.That(await Within(() => Station.Log.Recent(500).Any(entry => entry.Message.Contains("minutes it is held to, and was ended"))), Is.True,
                        "the station did not say the time limit ended it");

        }

        #endregion

        #region TheChallenge_IsGoodOnce_AndForAMinute()

        /// <summary>
        /// A challenge the station never gave, one an attempt took already -
        /// whatever came of it -, and one over a minute old are refused as
        /// BadChallenge, and the ticket stays as good as it was.
        /// </summary>
        [Test]
        public void TheChallenge_IsGoodOnce_AndForAMinute()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket   = MakeTicket();

            // Never given.
            var never    = RandomNumberGenerator.GetBytes(16);
            IsRefused(Station.TryStartOnTicket(never, ticket.Bytes, StartOf(ticket, never)), TicketRefusal.BadChallenge, "a challenge never given");

            // Taken by an attempt with rubbish.
            var taken    = Station.IssueTicketChallenge();
            var rubbish  = Station.TryStartOnTicket(taken.Value, ticket.Bytes, [ 0xA0 ]);
            Assert.That(rubbish.Started, Is.False, "rubbish started a charge");
            IsRefused(Station.TryStartOnTicket(taken.Value, ticket.Bytes, StartOf(ticket, taken.Value)), TicketRefusal.BadChallenge, "a challenge used before");

            // Over.
            var old      = Station.IssueTicketChallenge();
            Assert.That(old.NotAfter - old.IssuedAt, Is.EqualTo(ChargingStation.TicketChallengeLifetime));
            clock.Now   += ChargingStation.TicketChallengeLifetime + TimeSpan.FromSeconds(1);
            IsRefused(Station.TryStartOnTicket(old.Value, ticket.Bytes, StartOf(ticket, old.Value)), TicketRefusal.BadChallenge, "a challenge over");

            Assert.That(Station.WasStartedOn(ticket.Payload.Id), Is.False, "a refused ticket was written down as started on");

            // And the ticket, with a challenge just given.
            var started  = Start(ticket);
            Assert.That(started.Started, Is.True, started.ToString());

        }

        #endregion

        #region OneTicket_OneCharge_AlsoAfterARestart()

        /// <summary>
        /// A ticket started on is refused as AlreadyUsed - at another EVSE, and
        /// by the station made again from its directory, which reads it from
        /// its file.
        /// </summary>
        [Test]
        public async Task OneTicket_OneCharge_AlsoAfterARestart()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket   = MakeTicket();

            Assert.That(Start(ticket).Started, Is.True);

            IsRefused(Start(ticket, EVSE2), TicketRefusal.AlreadyUsed, "the same ticket again");

            var again = TestStations.New(Directory, Clock: clock);

            try
            {
                IsRefused(Start(ticket, EVSE2, again), TicketRefusal.AlreadyUsed, "the same ticket after a restart");
            }
            finally
            {
                await again.DisposeAsync();
            }

        }

        #endregion

        #region WithoutWhoItIs_NoTicketStarts()

        /// <summary>
        /// A station whose operator has no party id starts no ticket - refused
        /// as Unknown, with the reason in words - and writes nothing down.
        /// </summary>
        [Test]
        public async Task WithoutWhoItIs_NoTicketStarts()
        {

            var directory      = TestStations.TemporaryDirectory("tickets-nobody");
            var configuration  = Configuration;

            configuration["operator"] = new JObject(new JProperty("name", "GraphDefined"));

            var nobody         = TestStations.New(directory, configuration, Clock: clock);

            try
            {

                issuer = MakeIssuer();
                HoldTickets(nobody);

                var ticket   = MakeTicket();
                var refused  = Start(ticket, At: nobody);

                IsRefused(refused, TicketRefusal.Unknown, "a station without a party id");

                Assert.Multiple(() => {
                    Assert.That(refused.Why,                             Does.Contain("partyId"));
                    Assert.That(nobody.WasStartedOn(ticket.Payload.Id),  Is.False);
                    Assert.That(nobody.Transactions.All,                 Is.Empty);
                });

            }
            finally
            {
                await nobody.DisposeAsync();
                TestStations.Remove(directory);
            }

        }

        #endregion

        #region ABusyEVSE_IsRefused_AndTheTicketStaysGood()

        /// <summary>
        /// A ticket for an EVSE that is already charging is refused as Unknown
        /// - the paper has no reason of its own for it - and is not written
        /// down: at a free EVSE it starts.
        /// </summary>
        [Test]
        public void ABusyEVSE_IsRefused_AndTheTicketStaysGood()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            Assert.That(Start(MakeTicket()).Started, Is.True);

            var second   = MakeTicket();
            var refused  = Start(second, EVSE1);

            IsRefused(refused, TicketRefusal.Unknown, "a ticket for a busy EVSE");

            Assert.Multiple(() => {
                Assert.That(refused.Why,                             Does.Contain("already charging"));
                Assert.That(Station.WasStartedOn(second.Payload.Id), Is.False, "a refused ticket was written down as started on");
            });

            var started  = Start(second, EVSE2);

            Assert.Multiple(() => {
                Assert.That(started.Started,  Is.True, started.ToString());
                Assert.That(started.EVSE,     Is.EqualTo((Byte) 2));
            });

        }

        #endregion

        #region ThePower_IsCappedAtTheLimit()

        /// <summary>
        /// A charge on a ticket of DE*GDF draws no more than the 11 kW its
        /// operator takes, at an EVSE of 22 kW - while a ramp is over.
        /// </summary>
        [Test]
        public void ThePower_IsCappedAtTheLimit()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            Assert.That(Start(MakeTicket(KW: 50)).Started, Is.True);

            clock.Now += ChargingSession.RampUpTime + TimeSpan.FromSeconds(1);

            var now = Station.EVSEsNow().Single(evse => evse.EVSE.Id == 1);

            Assert.Multiple(() => {
                Assert.That(now.Session?.MaxPower_kW,  Is.EqualTo(11m));
                Assert.That(now.Power_kW,              Is.EqualTo(11m), "the power is not capped");
                Assert.That(now.PowerIsSimulated,      Is.True);
            });

        }

        #endregion

        #region TheEnergyLimit_EndsTheCharge_AsEnergyLimitReached()

        /// <summary>
        /// A ticket of 1 kWh: once the charge took it, it is ended, and the
        /// CSMS is told so - stoppedReason and triggerReason EnergyLimitReached.
        /// </summary>
        [Test]
        public async Task TheEnergyLimit_EndsTheCharge_AsEnergyLimitReached()
        {

            await using var csms = new CSMS();
            await Registered(csms, "2.1");

            issuer = MakeIssuer();
            HoldTickets(Station);

            Assert.That(Start(MakeTicket(Minutes: 120, KWh: 1)).Started, Is.True);

            // 11 kW: 1 kWh in some five and a half minutes.
            clock.Now += TimeSpan.FromMinutes(10);

            var events = await Sent(csms, "TransactionEvent", 2);

            Assert.Multiple(() => {
                Assert.That(events[1].Value<String>("eventType"),                          Is.EqualTo("Ended"));
                Assert.That(events[1].Value<String>("triggerReason"),                      Is.EqualTo("EnergyLimitReached"));
                Assert.That(events[1]["transactionInfo"]?.Value<String>("stoppedReason"),  Is.EqualTo("EnergyLimitReached"));
                Assert.That(events[1]["customData"],                                       Is.Null, "the evidence goes with the start alone");
            });

        }

        #endregion

        #region TheTimeLimit_EndsTheCharge_AsTimeLimitReached()

        /// <summary>
        /// A ticket of 30 minutes: once the charge ran them, it is ended as
        /// TimeLimitReached - and not a moment before.
        /// </summary>
        [Test]
        public async Task TheTimeLimit_EndsTheCharge_AsTimeLimitReached()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            Assert.That(Start(MakeTicket(Minutes: 30, KWh: 100)).Started, Is.True);

            clock.Now += TimeSpan.FromMinutes(29);

            await Task.Delay(ChargingStation.TicketLimitsCheckInterval * 3);

            Assert.That(Station.Transactions.All.Single().IsRunning, Is.True, "ended before its time");

            clock.Now += TimeSpan.FromMinutes(2);

            // Told to no back end, the transaction is let go of at its end.
            Assert.That(await Within(() => Station.Transactions.All.Count == 0), Is.True, "not ended at its time");

            Assert.That(Station.EVSEsNow().Single(evse => evse.EVSE.Id == 1).Session, Is.Null);

            // Said after the end was told, a moment later.
            Assert.That(await Within(() => Station.Log.Recent(500).Any(entry => entry.Message.Contains("minutes it is held to, and was ended"))), Is.True,
                        "the station did not say the time limit ended it");

        }

        #endregion

    }

}
