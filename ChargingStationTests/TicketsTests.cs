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
using System.Net;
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

using cloud.charging.open.ChargingStation.CommandLine;
using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.Tickets;

using URL   = org.GraphDefined.Vanaheimr.Hermod.HTTP.URL;
using CSMS  = cloud.charging.open.ChargingStation.Tests.TalkingToTheCSMSTests.CSMS;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The charging tickets this station starts on by itself (white paper
    /// "Charging Tickets", section 10): who it is to a ticket - the
    /// operator's party id and country, the id of each EVSE -, the ticket
    /// issuers and the status lists the CSMS gives over OCPP 2.1 or 1.6, all or
    /// nothing and kept over a restart, the clock floor they raise, and what
    /// the operator takes of each EMSP's tickets at the most - in the file, at
    /// the JSON API and at the console.
    /// </summary>
    [TestFixture]
    public class TicketsTests : AChargingStationTests
    {

        #region Data

        private const           String          EMSP     = "DE*GDF";

        private static readonly SecureRandom    random   = new ();
        private static          Int64           serial   = 1;

        #endregion

        #region Configuration

        /// <summary>
        /// A station of DE*GEF with three EVSEs - a DC one, an AC one of three
        /// phases, and a Tesla one of 11 kW - of which the last has no id in
        /// the roaming networks, and limits for every EMSP and for DE*GDF.
        /// </summary>
        protected override JObject Configuration
        {
            get
            {

                var configuration = TestStations.Offline;

                configuration.Add(new JProperty("operator", new JObject(
                    new JProperty("name",       "GraphDefined"),
                    new JProperty("partyId",    "de*gef"),
                    new JProperty("country",    "de")
                )));

                configuration.Add(new JProperty("evses", new JArray(
                    EVSE(1, "cCCS2",  150.0, "DE*GEF*E2*1"),
                    EVSE(2, "sType2",  22.0, "DE*GEF*E2*2"),
                    EVSE(3, "cTesla",  11.0, null)
                )));

                configuration.Add(new JProperty("tickets", new JObject(
                    new JProperty("limits", new JObject(
                        new JProperty("*",       new JObject(new JProperty("kW", 11), new JProperty("minutes", 120))),
                        new JProperty(EMSP,      new JObject(new JProperty("kWh", 20)))
                    ))
                )));

                return configuration;

            }
        }

        private static JObject EVSE(Int32    Id,
                                    String   Connector,
                                    Double   MaxPower_kW,
                                    String?  EVSEId)
        {

            var evse = new JObject(
                           new JProperty("id",                 Id),
                           new JProperty("connectors",         new JArray(Connector)),
                           new JProperty("maxPower_kW",        MaxPower_kW),
                           new JProperty("operative",          true),
                           new JProperty("physicalReference",  $"{(Char) ('A' + Id - 1)}")
                       );

            if (EVSEId is not null)
                evse["evseId"] = EVSEId;

            return evse;

        }

        #endregion


        #region (private) Issuer / MakeIssuer(NotAfter) / SignedList(...)

        private sealed record Issuer(AsymmetricKeyParameter  PrivateKey,
                                     String                  PEM,
                                     String                  KeyIdHex);

        /// <summary>
        /// A ticket issuer of ES256: its key, its certificate as PEM, and its
        /// kid - the SHA-256 of the certificate - as hex.
        /// </summary>
        private static Issuer MakeIssuer(DateTimeOffset? NotAfter = null)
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
            generator509.SetNotAfter              ((NotAfter ?? DateTimeOffset.UtcNow.AddYears(1)).UtcDateTime);
            generator509.SetSubjectPublicKeyInfo  (SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(pair.Public));

            var der           = generator509.Generate(new Asn1SignatureFactory("SHA256WITHECDSA", pair.Private, random)).GetEncoded();

            return new Issuer(pair.Private,
                              "-----BEGIN CERTIFICATE-----\n" +
                              Convert.ToBase64String(der, Base64FormattingOptions.InsertLineBreaks) +
                              "\n-----END CERTIFICATE-----\n",
                              Convert.ToHexString(SHA256.HashData(der)));

        }

        /// <summary>
        /// A status list of DE*GDF, signed by the given issuer: signed the given
        /// time ago - an hour unless told -, believed for a day from then.
        /// </summary>
        private static Byte[] SignedList(Issuer           SignedBy,
                                         DateTimeOffset   IssuedAt,
                                         params Byte[][]  Revoked)

            => COSESign.Sign(new TicketStatusList(EMSP, IssuedAt, IssuedAt.AddDays(1), TicketStatusList.Sorted(Revoked)).Encode(),
                             SignedBy.PrivateKey,
                             ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, Convert.FromHexString(SignedBy.KeyIdHex)),
                             BodyProtectedHeader: new COSEHeaders((COSEHeaderLabel.ContentType, CBORValue.FromText(TicketStatusList.ContentType)))).ToByteArray();

        /// <summary>
        /// A time a status list is signed at: whole seconds, as CBOR carries
        /// them, the given hours ago.
        /// </summary>
        private static DateTimeOffset HoursAgo(Int32 Hours)
        {
            var now = DateTimeOffset.UtcNow.AddHours(-Hours);
            return new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero);
        }

        private static Byte[] TicketId(Byte Fill)
            => [.. Enumerable.Repeat(Fill, TicketStatusList.IdLength)];

        #endregion

        #region (private) Registered(CSMS, Version = "2.1") / Ask(CSMS, Action, Payload) / SetIssuers(...) / SetStatus(...)

        private async Task Registered(CSMS    CSMS,
                                      String  Version = "2.1")
        {

            Assert.That(Station.Connections.TryAddConnection(I18NString.Create($"A CSMS of OCPP {Version}"), URL.Parse($"ws://127.0.0.1:{CSMS.Port}/cs001"), "CSMS", true, null, null,
                                                             out _, out var error, OCPPVersion: Version),
                        Is.True, error);

            _ = Station.SendBootNotifications();

            Assert.That(await Within(() => Station.RegistrationJSON()[Version]?["state"]?.Value<String>() == "Accepted"), Is.True,
                        $"the station did not register: {Station.RegistrationJSON().ToString(Formatting.None)}");

        }

        /// <summary>
        /// Send the station a request, as the CSMS does, and answer what it
        /// answered with.
        /// </summary>
        private static async Task<JObject> Ask(CSMS     CSMS,
                                               String   Action,
                                               JObject  Payload)
        {

            var id = Guid.NewGuid().ToString();

            await CSMS.Ask(new JArray(2, id, Action, Payload).ToString(Formatting.None));

            var answer = await CSMS.Sent(message => message[0].Value<Int32>() is 3 or 4 &&
                                                    message[1].Value<String>() == id);

            Assert.That(answer, Is.Not.Null, $"the station did not answer a {Action}");
            Assert.That(answer![0].Value<Int32>(), Is.EqualTo(3), $"the station refused a {Action}: {answer.ToString(Formatting.None)}");

            return (JObject) answer[2];

        }

        private static Task<JObject> SetIssuers(CSMS                       CSMS,
                                                params (String Algorithm,
                                                        String KeyId,
                                                        String PEM)[]      Issuers)

            => Ask(CSMS, "SetTicketIssuers", new JObject(
                             new JProperty("emsp",     EMSP),
                             new JProperty("issuers",  new JArray(Issuers.Select(issuer => new JObject(
                                                                                               new JProperty("algorithm",  issuer.Algorithm),
                                                                                               new JProperty("kid",        issuer.KeyId),
                                                                                               new JProperty("pem",        issuer.PEM)
                                                                                           ))))
                         ));

        private static (String, String, String) Given(Issuer Issuer)
            => ("ES256", Issuer.KeyIdHex, Issuer.PEM);

        private static Task<JObject> SetStatus(CSMS    CSMS,
                                               Byte[]  Status)

            => Ask(CSMS, "SetTicketStatus", new JObject(
                             new JProperty("emsp",    EMSP),
                             new JProperty("status",  Convert.ToBase64String(Status))
                         ));

        private static void IsAccepted(JObject Response, String What)
            => Assert.That(Response["status"]?.Value<String>(), Is.EqualTo("Accepted"), $"{What}: {Response.ToString(Formatting.None)}");

        private static void IsRejected(JObject Response, String Reason, String What)
        {
            Assert.That(Response["status"]?.Value<String>(),                     Is.EqualTo("Rejected"), $"{What}: {Response.ToString(Formatting.None)}");
            Assert.That(Response["statusInfo"]?["reasonCode"]?.Value<String>(),  Is.EqualTo(Reason),     $"{What}: {Response.ToString(Formatting.None)}");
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


        #region TheIssuersAndTheStatusList_AreTakenOverOCPP_AndKeptOverARestart()

        /// <summary>
        /// The CSMS gives the issuers of an EMSP and its status list: both are
        /// taken, the clock floor is the list's iat - and a station made again
        /// from the same directory holds all of it, read back from tickets.json.
        /// </summary>
        [Test]
        public async Task TheIssuersAndTheStatusList_AreTakenOverOCPP_AndKeptOverARestart()
        {

            await using var csms  = new CSMS();
            await Registered(csms);

            var issuer            = MakeIssuer();
            var iat               = HoursAgo(1);

            IsAccepted(await SetIssuers(csms, Given(issuer)),                                  "the issuers were not taken");
            IsAccepted(await SetStatus (csms, SignedList(issuer, iat, TicketId(1), TicketId(2))), "the status list was not taken");

            Assert.Multiple(() => {
                Assert.That(Station.IssuersOf(EMSP).Select(held => Convert.ToHexString(held.KeyId)),  Is.EqualTo(new[] { issuer.KeyIdHex }));
                Assert.That(Station.StatusListOf(EMSP)?.Revoked.Count,                                Is.EqualTo(2));
                Assert.That(Station.StatusListOf(EMSP)!.IsRevoked(TicketId(1)),                       Is.True);
                Assert.That(Station.TicketClockFloor,                                                  Is.EqualTo(iat));
                Assert.That(File.Exists(Path.Combine(Directory, TicketStore.DefaultFileName)),          Is.True, "nothing was written to disk");
            });

            var again = TestStations.New(Directory);

            try
            {
                Assert.Multiple(() => {
                    Assert.That(again.Tickets.EMSPs,                                                       Is.EqualTo(new[] { EMSP }));
                    Assert.That(again.IssuersOf(EMSP).Select(held => Convert.ToHexString(held.KeyId)),   Is.EqualTo(new[] { issuer.KeyIdHex }));
                    Assert.That(again.StatusListOf(EMSP)?.Revoked.Count,                                 Is.EqualTo(2));
                    Assert.That(again.StatusListOf(EMSP)?.IssuedAt,                                      Is.EqualTo(iat));
                    Assert.That(again.TicketClockFloor,                                                   Is.EqualTo(iat));
                });
            }
            finally
            {
                await again.DisposeAsync();
            }

        }

        #endregion

        #region OCPP16_TheIssuersAndTheStatusList_AreTakenAsOverOCPP21()

        /// <summary>
        /// A CSMS of OCPP 1.6 gives the issuers and the status list with the
        /// same two messages (Achim, 2026-12-11): taken as over OCPP 2.1, and
        /// refused with the same reasons in the statusInfo.
        /// </summary>
        [Test]
        public async Task OCPP16_TheIssuersAndTheStatusList_AreTakenAsOverOCPP21()
        {

            await using var csms  = new CSMS();
            await Registered(csms, "1.6");

            var issuer            = MakeIssuer();
            var stranger          = MakeIssuer();
            var iat               = HoursAgo(1);

            IsRejected(await SetStatus (csms, SignedList(issuer, iat)),                         ChargingStation.UnknownIssuerReason, "a list without an issuer held");
            IsAccepted(await SetIssuers(csms, Given(issuer)),                                   "the issuers were not taken");
            IsRejected(await SetIssuers(csms, ("ES256", stranger.KeyIdHex, issuer.PEM)),         ChargingStation.InvalidIssuerReason, "a kid not of its certificate");
            IsAccepted(await SetStatus (csms, SignedList(issuer, iat, TicketId(1), TicketId(2))), "the status list was not taken");

            Assert.Multiple(() => {
                Assert.That(Station.IssuersOf(EMSP).Select(held => Convert.ToHexString(held.KeyId)),  Is.EqualTo(new[] { issuer.KeyIdHex }));
                Assert.That(Station.StatusListOf(EMSP)?.Revoked.Count,                                Is.EqualTo(2));
                Assert.That(Station.TicketClockFloor,                                                  Is.EqualTo(iat));
            });

        }

        #endregion

        #region TheIssuers_AreAllOrNothing_AndNoneTakesThemAway()

        /// <summary>
        /// One issuer that is not believed refuses all of them, and the ones
        /// held before stay; the same one twice is refused too; none at all
        /// takes the issuers of the EMSP away.
        /// </summary>
        [Test]
        public async Task TheIssuers_AreAllOrNothing_AndNoneTakesThemAway()
        {

            await using var csms  = new CSMS();
            await Registered(csms);

            var first             = MakeIssuer();
            var second            = MakeIssuer();
            var other             = MakeIssuer();

            IsAccepted(await SetIssuers(csms, Given(first)), "a good issuer was not taken");

            // Its kid is another certificate's.
            IsRejected(await SetIssuers(csms, Given(second), ("ES256", other.KeyIdHex, second.PEM)), ChargingStation.InvalidIssuerReason, "a kid not of its certificate");
            IsRejected(await SetIssuers(csms, Given(second), ("XS999", second.KeyIdHex, second.PEM)), ChargingStation.InvalidIssuerReason, "an algorithm nobody knows");
            // Given twice the same, OCPP already makes it one: written another way, the station does.
            IsRejected(await SetIssuers(csms, Given(second), ("ES256", second.KeyIdHex, second.PEM.Replace("\n", "\r\n"))),
                                                                                                     ChargingStation.InvalidIssuerReason, "the same issuer twice");

            Assert.That(Station.IssuersOf(EMSP).Select(held => Convert.ToHexString(held.KeyId)), Is.EqualTo(new[] { first.KeyIdHex }),
                        "a refused SetTicketIssuers changed what is held");

            IsAccepted(await SetIssuers(csms, Given(first), Given(second)), "two good issuers were not taken");
            Assert.That(Station.IssuersOf(EMSP).Count(), Is.EqualTo(2));

            IsAccepted(await SetIssuers(csms), "no issuers were not taken");
            Assert.Multiple(() => {
                Assert.That(Station.IssuersOf(EMSP),  Is.Empty, "none did not take them away");
                Assert.That(Station.Tickets.EMSPs,    Is.Empty, "an EMSP with nothing is still held");
            });

        }

        #endregion

        #region AStatusList_IsTakenOnlyFromAnIssuer_AndOnlyLater()

        /// <summary>
        /// A status list is taken where one of the EMSP's issuers signed it and
        /// it is later than the one held: UnknownIssuer where no issuer is held
        /// or another one signed it, NotLater for the same list again or an
        /// older one, InvalidValue for something that is no status list - and
        /// the clock floor goes up with the lists taken, never down.
        /// </summary>
        [Test]
        public async Task AStatusList_IsTakenOnlyFromAnIssuer_AndOnlyLater()
        {

            await using var csms  = new CSMS();
            await Registered(csms);

            var issuer            = MakeIssuer();
            var stranger          = MakeIssuer();
            var earlier           = HoursAgo(3);
            var later             = HoursAgo(1);

            IsRejected(await SetStatus(csms, SignedList(issuer, later)), ChargingStation.UnknownIssuerReason, "a list without an issuer held");

            IsAccepted(await SetIssuers(csms, Given(issuer)), "the issuer was not taken");

            IsRejected(await SetStatus(csms, SignedList(stranger, later)),      ChargingStation.UnknownIssuerReason, "a list signed by a stranger");
            IsRejected(await SetStatus(csms, [ 0x01, 0x02, 0x03, 0x04 ]),       ChargingStation.InvalidValueReason,  "four bytes");

            Assert.That(Station.TicketClockFloor, Is.Null, "a list that was not taken raised the floor");

            IsAccepted(await SetStatus(csms, SignedList(issuer, later, TicketId(7))), "the list was not taken");

            IsRejected(await SetStatus(csms, SignedList(issuer, later)),         ChargingStation.NotLaterReason,      "the same iat again");
            IsRejected(await SetStatus(csms, SignedList(issuer, earlier)),       ChargingStation.NotLaterReason,      "an older list");

            Assert.Multiple(() => {
                Assert.That(Station.StatusListOf(EMSP)!.IsRevoked(TicketId(7)),  Is.True, "a refused list replaced the one held");
                Assert.That(Station.TicketClockFloor,                            Is.EqualTo(later));
                Assert.That(Station.TicketTime,                                  Is.GreaterThanOrEqualTo(later));
            });

            // Taking the issuers away keeps the list and the floor.
            IsAccepted(await SetIssuers(csms), "no issuers were not taken");

            Assert.Multiple(() => {
                Assert.That(Station.StatusListOf(EMSP),  Is.Not.Null, "the list went with the issuers");
                Assert.That(Station.TicketClockFloor,    Is.EqualTo(later));
            });

        }

        #endregion

        #region TheStartedTickets_AreRememberedOnce()

        /// <summary>
        /// A ticket is started on once: the second time is refused, and the
        /// station made again from its directory remembers it - until it is
        /// over.
        /// </summary>
        [Test]
        public async Task TheStartedTickets_AreRememberedOnce()
        {

            var over = DateTimeOffset.UtcNow.AddMinutes(-1);

            Assert.That(Station.Tickets.TryMarkStarted(TicketId(1), DateTimeOffset.UtcNow.AddHours(1), out var error),  Is.True,  error);
            Assert.That(Station.Tickets.TryMarkStarted(TicketId(1), DateTimeOffset.UtcNow.AddHours(1), out _),          Is.False, "a ticket was started on twice");
            Assert.That(Station.Tickets.TryMarkStarted(TicketId(2), over,                                out error),     Is.True,  error);

            Assert.That(Station.WasStartedOn(TicketId(1)), Is.True);

            var again = TestStations.New(Directory);

            try
            {
                Assert.Multiple(() => {
                    Assert.That(again.WasStartedOn(TicketId(1)),                  Is.True,  "the ticket started on was forgotten");
                    Assert.That(again.WasStartedOn(TicketId(2)),                  Is.False, "a ticket that is over was kept");
                    Assert.That(again.Tickets.StartedOn(DateTimeOffset.UtcNow),   Is.EqualTo(1));
                });
            }
            finally
            {
                await again.DisposeAsync();
            }

        }

        #endregion


        #region WhoTheStationIs_ToATicket()

        /// <summary>
        /// The operator's party id and country, upper-cased, and the EVSEs a
        /// ticket may name - those with an id - with the power types of their
        /// connectors.
        /// </summary>
        [Test]
        public void WhoTheStationIs_ToATicket()
        {

            IOfflineTicketHolder holder = Station;

            Assert.Multiple(() => {

                Assert.That(holder.CPO,      Is.EqualTo("DE*GEF"));
                Assert.That(holder.Country,  Is.EqualTo("DE"));

                Assert.That(holder.EVSEs.Select(evse => $"{evse.Id}={String.Join(",", evse.PowerTypes)}"),
                            Is.EqualTo(new[] { "DE*GEF*E2*1=DC", "DE*GEF*E2*2=AC_3_PHASE" }),
                            "an EVSE without an id may not be named by a ticket");

                Assert.That(Station.EVSEs.Single(evse => evse.Id == 3).PowerTypes,  Is.EqualTo(new[] { "AC_1_PHASE" }), "a Tesla connector of 11 kW");
                Assert.That(Station.WhyNoTickets,                                    Is.Null);

            });

        }

        #endregion

        #region TheIdentity_IsParsedChecked_AndWrittenBackAsRead()

        /// <summary>
        /// The party id, the country and the ids of the EVSEs: optional, read
        /// upper-cased, refused where they are not what they are to be - an
        /// EVSE id twice, also written another way, among them - and written
        /// back as they were read.
        /// </summary>
        [Test]
        public void TheIdentity_IsParsedChecked_AndWrittenBackAsRead()
        {

            Assert.That(StationConfiguration.TryParse(Configuration, out var configuration, out var error), Is.True, error);

            Assert.Multiple(() => {
                Assert.That(configuration!.Operator?.PartyId,                       Is.EqualTo("DE*GEF"));
                Assert.That(configuration.Operator?.Country,                         Is.EqualTo("DE"));
                Assert.That(configuration.EVSEs!.Select(evse => evse.EVSEId),        Is.EqualTo(new[] { "DE*GEF*E2*1", "DE*GEF*E2*2", null }));
            });

            var written = configuration!.ToJSON();

            Assert.That(StationConfiguration.TryParse(written, out var reread, out error), Is.True, error);
            Assert.That(reread!.ToJSON().ToString(Formatting.None), Is.EqualTo(written.ToString(Formatting.None)), "not written back as it was read");

            Assert.That(StationConfiguration.TryParse(new JObject(new JProperty("operator", new JObject(new JProperty("name", "Nobody")))), out var none, out error), Is.True, error);
            Assert.Multiple(() => {
                Assert.That(none!.Operator?.PartyId,  Is.Null);
                Assert.That(none.Operator?.Country,   Is.Null);
            });

            void IsRefused(JObject Changed, String What)
                => Assert.That(StationConfiguration.TryParse(Changed, out _, out _), Is.False, What);

            var badParty    = Configuration;
            badParty["operator"]!["partyId"] = "DEGEF";
            IsRefused(badParty, "a party id without its star");

            var badCountry  = Configuration;
            badCountry["operator"]!["country"] = "DEU";
            IsRefused(badCountry, "a country of three letters");

            var twice       = Configuration;
            twice["evses"]![2]!["evseId"] = "de-gef-e2-1";
            IsRefused(twice, "an EVSE id twice, written another way");

            var blank       = Configuration;
            blank["evses"]![2]!["evseId"] = "DE*GEF E2*3";
            IsRefused(blank, "an EVSE id with a blank");

        }

        #endregion

        #region TheTicketsSection_IsParsedChecked_AndWrittenBackAsRead()

        /// <summary>
        /// The "tickets" section: limits by EMSP and for "*", each value
        /// optional and more than 0, written back as read - and LimitsOf an
        /// EMSP its own entry, else the one of "*", else none.
        /// </summary>
        [Test]
        public void TheTicketsSection_IsParsedChecked_AndWrittenBackAsRead()
        {

            var section = new JObject(
                              new JProperty("limits", new JObject(
                                  new JProperty("de*gdf",  new JObject(new JProperty("kWh", 20.5))),
                                  new JProperty("*",       new JObject(new JProperty("kW", 11), new JProperty("minutes", 120)))
                              ))
                          );

            Assert.That(TicketsConfiguration.TryParse(section, out var tickets, out var error), Is.True, error);

            Assert.Multiple(() => {

                Assert.That(tickets!.LimitsOf("DE*GDF"),  Is.EqualTo(new StationTicketLimits(KWh: 20.5m)),             "its own entry, and nothing of \"*\"");
                Assert.That(tickets.LimitsOf("de*gdf"),   Is.EqualTo(new StationTicketLimits(KWh: 20.5m)),             "asked in lower case");
                Assert.That(tickets.LimitsOf("DE*XYZ"),   Is.EqualTo(new StationTicketLimits(KW: 11m, Minutes: 120)),  "an EMSP without an entry");

                Assert.That(new TicketsConfiguration().LimitsOf("DE*GDF"), Is.Null, "no limits at all");

                var own = new TicketsConfiguration(new Dictionary<String, StationTicketLimits> { [EMSP] = new (KW: 7m) });
                Assert.That(own.LimitsOf("DE*XYZ"),       Is.Null, "an EMSP without an entry, and no \"*\"");

            });

            var written = tickets!.ToJSON();

            Assert.That(TicketsConfiguration.TryParse(written, out var reread, out error), Is.True, error);
            Assert.That(reread!.ToJSON().ToString(Formatting.None), Is.EqualTo(written.ToString(Formatting.None)), "not written back as it was read");
            Assert.That(((JObject) written["limits"]!).Properties().First().Name, Is.EqualTo("*"), "\"*\" is not written first");

            void IsRefused(String Limits, String What)
                => Assert.That(TicketsConfiguration.TryParse(new JObject(new JProperty("limits", JObject.Parse(Limits))), out _, out _), Is.False, What);

            IsRefused("""{ "DE*GDF": { "kW": 0 } }""",            "a kW of 0");
            IsRefused("""{ "DE*GDF": { "kWh": -1 } }""",          "a negative kWh");
            IsRefused("""{ "DE*GDF": { "minutes": 1.5 } }""",     "half a minute");
            IsRefused("""{ "DE*GDF": { "euro": 5 } }""",          "a limit nobody knows");
            IsRefused("""{ "DEGDF": { "kW": 5 } }""",             "an EMSP that is no party");
            IsRefused("""{ "DE*GDF": {}, "de*gdf": {} }""",       "an EMSP twice");

        }

        #endregion


        #region TheLimits_AreChangedAtTheAPI_AndKeptInTheFile()

        /// <summary>
        /// PUT /api/v1/configuration/tickets: the limits replaced all at once,
        /// held at once and written to the configuration file; refused ones
        /// leave everything as it was.
        /// </summary>
        [Test]
        public async Task TheLimits_AreChangedAtTheAPI_AndKeptInTheFile()
        {

            using var http  = await SignedIn();

            var shown       = await GetJSON(http, "api/v1/configuration/tickets");

            Assert.That(shown["limits"]?["*"]?["minutes"]?.Value<Int32>(), Is.EqualTo(120));

            var response    = await http.PutAsync("api/v1/configuration/tickets",
                                                  JSONBody(new JProperty("limits", new JObject(
                                                      new JProperty("de*xyz", new JObject(new JProperty("kW", 3.7)))
                                                  ))));

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());

            Assert.Multiple(() => {
                Assert.That(Station.LimitsOf("DE*XYZ"),  Is.EqualTo(new StationTicketLimits(KW: 3.7m)));
                Assert.That(Station.LimitsOf(EMSP),      Is.Null, "the limits were not replaced all at once");
            });

            var file        = TheConfigurationFile.In(Directory);

            Assert.That(file["tickets"]?["limits"]?["DE*XYZ"]?["kW"]?.AsDecimal(), Is.EqualTo(3.7m), file.ToString());

            var refused     = await http.PutAsync("api/v1/configuration/tickets",
                                                  JSONBody(new JProperty("limits", new JObject(
                                                      new JProperty("*", new JObject(new JProperty("kWh", 0)))
                                                  ))));

            Assert.Multiple(() => {
                Assert.That(refused.IsSuccessStatusCode,  Is.False, "a kWh of 0 was taken");
                Assert.That(Station.LimitsOf("DE*XYZ"),   Is.EqualTo(new StationTicketLimits(KW: 3.7m)), "a refused change changed something");
            });

        }

        #endregion

        #region AReader_SeesTheTickets_ButChangesNoLimit()

        /// <summary>
        /// GET /api/v1/tickets and GET /api/v1/configuration/tickets for
        /// whoever may read them; PUT only for the operator and above.
        /// </summary>
        [Test]
        public async Task AReader_SeesTheTickets_ButChangesNoLimit()
        {

            using var http  = await SignedIn();

            await Become("viewer", "systemadmin");

            var tickets     = await GetJSON(http, "api/v1/tickets");

            Assert.Multiple(() => {
                Assert.That(tickets["identity"]?["partyId"]?.Value<String>(),   Is.EqualTo("DE*GEF"));
                Assert.That(tickets["identity"]?["country"]?.Value<String>(),   Is.EqualTo("DE"));
                Assert.That(tickets["identity"]?["complete"]?.Value<Boolean>(),  Is.True);
                Assert.That(tickets["identity"]?["evses"]?.Select(evse => evse["evseId"]?.Value<String>()),
                            Is.EqualTo(new[] { "DE*GEF*E2*1", "DE*GEF*E2*2", null }));
                Assert.That(tickets["identity"]?["evses"]?[0]?["powerTypes"]?.Values<String>(), Is.EqualTo(new[] { "DC" }));
                Assert.That(tickets["limits"]?["DE*GDF"]?["kWh"]?.Value<Decimal>(),             Is.EqualTo(20m));
                Assert.That(tickets["emsps"],                                                  Is.Empty);
                Assert.That(tickets["clockFloor"]?.Type,                                       Is.EqualTo(JTokenType.Null));
            });

            var response    = await http.PutAsync("api/v1/configuration/tickets",
                                                  JSONBody(new JProperty("limits", new JObject())));

            Assert.Multiple(() => {
                Assert.That(response.StatusCode,          Is.EqualTo(HttpStatusCode.Forbidden));
                Assert.That(Station.LimitsOf(EMSP),       Is.Not.Null, "a reader took the limits away");
            });

        }

        #endregion

        #region TheConsole_ShowsTheTickets_AndSetsALimit()

        /// <summary>
        /// "tickets" shows who the station is to a ticket, its clock floor and
        /// its limits; "tickets limit" sets the limits of one EMSP, or removes
        /// them, and refuses what the file would.
        /// </summary>
        [Test]
        public async Task TheConsole_ShowsTheTickets_AndSetsALimit()
        {

            Task<String[]> Tickets(params String[] Arguments)
                => new TicketsCommand(new StationCLI(Station)).Execute([ TicketsCommand.CommandName, .. Arguments ], CancellationToken.None);

            var shown = await Tickets();

            Assert.Multiple(() => {
                Assert.That(shown, Has.Some.StartsWith("starts:      tickets by itself, as DE*GEF in DE"));
                Assert.That(shown, Has.Some.EqualTo("EVSE 1:      DE*GEF*E2*1, DC"));
                Assert.That(shown, Has.Some.EqualTo("EVSE 3:      no evseId, AC_1_PHASE"));
                Assert.That(shown, Has.Some.StartsWith("clock floor: none"));
                Assert.That(shown, Has.Some.StartsWith("limits:      *:"));
                Assert.That(shown, Has.Some.StartsWith("EMSPs:       none"));
            });

            await Tickets("limit", "de*xyz", "kW=7.4", "minutes=90");

            Assert.That(Station.LimitsOf("DE*XYZ"), Is.EqualTo(new StationTicketLimits(KW: 7.4m, Minutes: 90)));

            await Tickets("limit", EMSP, "remove");

            Assert.That(Station.LimitsOf(EMSP), Is.EqualTo(Station.LimitsOf("DE*NONE")), "the removed EMSP does not fall back to \"*\"");

            var refused  = await Tickets("limit", "*", "kWh=0");
            var halfSaid = await Tickets("limit", "*");

            Assert.Multiple(() => {
                Assert.That(refused.Single(),             Does.Contain("kWh"), "the refusal does not say what");
                Assert.That(Station.LimitsOf("DE*NONE"),  Is.EqualTo(new StationTicketLimits(KW: 11m, Minutes: 120)), "a refused limit changed something");
                Assert.That(halfSaid.Single(),            Does.StartWith("Usage:"));
            });

        }

        #endregion

    }

}
