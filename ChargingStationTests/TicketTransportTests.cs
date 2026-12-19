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

using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;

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

using cloud.charging.open.ChargingStation.Tickets;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;
using org.GraphDefined.Vanaheimr.COSE;

using MovableClock  = cloud.charging.open.ChargingStation.Tests.KioskTests.MovableClock;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A phone hands a charging ticket over to the station over NFC and over
    /// BLE (white paper "Charging Tickets", section 10.7), against a phone
    /// simulated here: the station as the reader of a phone that emulates a
    /// card - SELECT, CHALLENGE in command chaining, GET TICKET in response
    /// chaining, RESULT -, and as the GATT server a phone writes its nonce and
    /// its map to, the challenge and the answer indicated in framed pieces.
    /// The station starts a charge on a ticket and stops it when the phone
    /// asks with a stop request of version 2 (section 10.6).
    /// </summary>
    /// <remarks>
    /// The station is of DE*GEF, "DE*GEF*S2", with four EVSEs: its challenge,
    /// signed with its own key, is then longer than one short APDU.
    /// </remarks>
    [TestFixture]
    public class TicketTransportTests : AChargingStationTests
    {

        #region Data

        private const           String          EMSP       = "DE*GDF";
        private const           String          StationId  = "DE*GEF*S2";
        private const           String          EVSE1      = "DE*GEF*E2*1";
        private const           String          EVSE2      = "DE*GEF*E2*2";

        private static readonly SecureRandom    random     = new ();
        private static          Int64           serial     = 1;

        private MovableClock    clock   = new (DateTimeOffset.UtcNow);
        private Issuer          issuer  = null!;

        #endregion

        #region Configuration / Clock

        protected override JObject Configuration
            => ConfigurationOf(StationId);

        private static JObject ConfigurationOf(String? Id)
        {

            var configuration  = TestStations.Offline;

            var @operator      = new JObject(
                                     new JProperty("name",     "GraphDefined"),
                                     new JProperty("partyId",  "DE*GEF"),
                                     new JProperty("country",  "DE")
                                 );

            if (Id is not null)
                @operator.Add(new JProperty("stationId", Id));

            configuration.Add(new JProperty("operator", @operator));

            configuration.Add(new JProperty("evses", new JArray(
                Enumerable.Range(1, 4).Select(id => new JObject(
                    new JProperty("id",                 id),
                    new JProperty("connectors",         new JArray("sType2")),
                    new JProperty("maxPower_kW",        22.0),
                    new JProperty("operative",          true),
                    new JProperty("physicalReference",  $"{(Char) ('A' + id - 1)}"),
                    new JProperty("evseId",             $"DE*GEF*E2*{id}")
                ))
            )));

            return configuration;

        }

        /// <summary>
        /// A clock of its own for every test, at the real now.
        /// </summary>
        protected override TimeProvider? Clock
            => clock = new MovableClock(DateTimeOffset.UtcNow);

        #endregion


        #region (private) Issuer / Ticket / MakeIssuer() / MakeTicket(...) / StartOf(...) / StopOf(...) / Map(...)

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

        private static AsymmetricCipherKeyPair P256()
        {
            var generator = new ECKeyPairGenerator("EC");
            generator.Init(new ECKeyGenerationParameters(SecObjectIdentifiers.SecP256r1, random));
            return generator.GenerateKeyPair();
        }

        /// <summary>
        /// A ticket issuer of DE*GDF, of ES256.
        /// </summary>
        private static Issuer MakeIssuer()
        {

            var pair          = P256();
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
        /// A ticket of DE*GDF of ES256, good from an hour ago for a week, for
        /// two hours and 20 kWh.
        /// </summary>
        private Ticket MakeTicket()
        {

            var pair     = P256();

            var payload  = new ChargingTicket(Id:          RandomNumberGenerator.GetBytes(16),
                                              EMSP:        EMSP,
                                              Key:         COSEKey.From((ECPrivateKeyParameters) pair.Private).ToPublicCOSEKey(),
                                              NotBefore:   WholeSeconds(clock.Now.AddHours(-1)),
                                              NotAfter:    WholeSeconds(clock.Now.AddDays(7)),
                                              MaxMinutes:  120,
                                              MaxKWh:      20,
                                              Version:     3);

            var message  = COSESign.Sign(payload.Encode(),
                                         pair.Private,
                                         ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, ChargingTicket.TicketKeyId),
                                         BodyProtectedHeader: ChargingTicket.BodyHeader).
                                    AddSignature(issuer.PrivateKey,
                                                 ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, Convert.FromHexString(issuer.KeyIdHex)));

            return new Ticket(message.ToByteArray(), payload, pair.Private);

        }

        /// <summary>
        /// A start request of version 2, signed by the ticket's key.
        /// </summary>
        private Byte[] StartOf(Ticket  Ticket,
                               Byte[]  Challenge,
                               String  EVSE = EVSE1)

            => Request(Ticket.Key,
                       TicketRequest.StartContentType,
                       new ("typ",        TicketRequest.StartType),
                       new ("v",          2L),
                       new ("ticket",     SHA256.HashData(Ticket.Bytes)),
                       new ("evse",       EVSE),
                       new ("at",         clock.Now.ToUnixTimeSeconds()),
                       new ("nonce",      RandomNumberGenerator.GetBytes(16)),
                       new ("challenge",  Challenge));

        /// <summary>
        /// A stop request of version 2, naming the start by the SHA-256 of the
        /// start request as it was sent, signed by the given key - the
        /// ticket's, but where another's is given.
        /// </summary>
        private Byte[] StopOf(Ticket                   Ticket,
                              Byte[]                   Start,
                              Byte[]                   Challenge,
                              AsymmetricKeyParameter?  Key = null)

            => Request(Key ?? Ticket.Key,
                       TicketRequest.StopContentType,
                       new ("typ",        TicketRequest.StopType),
                       new ("v",          2L),
                       new ("ticket",     SHA256.HashData(Ticket.Bytes)),
                       new ("start",      SHA256.HashData(Start)),
                       new ("at",         clock.Now.ToUnixTimeSeconds()),
                       new ("nonce",      RandomNumberGenerator.GetBytes(16)),
                       new ("challenge",  Challenge));

        private static Byte[] Request(AsymmetricKeyParameter                       Key,
                                      String                                       ContentType,
                                      params KeyValuePair<CBORValue, CBORValue>[]  Fields)

            => COSESign.Sign(CBORValue.FromMap(Fields).ToByteArray(),
                             Key,
                             ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, ChargingTicket.TicketKeyId),
                             BodyProtectedHeader: new COSEHeaders((COSEHeaderLabel.ContentType, CBORValue.FromText(ContentType)))).ToByteArray();

        /// <summary>
        /// The map a phone sends: {"ticket", "start"} or {"ticket", "stop"}.
        /// </summary>
        private static Byte[] Map(Ticket  Ticket,
                                  String  Kind,
                                  Byte[]  Request)

            => CBORValue.FromMap([ new ("ticket", Ticket.Bytes), new (Kind, Request) ]).ToByteArray();

        private static DateTimeOffset WholeSeconds(DateTimeOffset Time)
            => DateTimeOffset.FromUnixTimeSeconds(Time.ToUnixTimeSeconds());

        #endregion

        #region (private) HoldTickets(Station) / Answer(Kind, Done, Reason)

        /// <summary>
        /// Give the station the issuer of DE*GDF and its status list.
        /// </summary>
        private void HoldTickets(ChargingStation Station)
        {

            var issuedAt  = WholeSeconds(clock.Now.AddHours(-1));
            var list      = COSESign.Sign(new TicketStatusList(EMSP, issuedAt, issuedAt.AddDays(1), TicketStatusList.Sorted([])).Encode(),
                                          issuer.PrivateKey,
                                          ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, Convert.FromHexString(issuer.KeyIdHex)),
                                          BodyProtectedHeader: new COSEHeaders((COSEHeaderLabel.ContentType, CBORValue.FromText(TicketStatusList.ContentType)))).ToByteArray();

            Assert.That(Station.TrySetTicketIssuers(EMSP, [ ("ES256", issuer.KeyIdHex, issuer.PEM) ], out _, out var error), Is.True, error);
            Assert.That(Station.TryTakeTicketStatus(EMSP, list, out _, out error),                                             Is.True, error);

        }

        /// <summary>
        /// The answer of the station, as the phone reads it: whether, and why not.
        /// </summary>
        private static (Boolean Done, String? Reason) Answer(Byte[]  Answer,
                                                             String  Kind = "started")
        {

            var map = CBORValue.Parse(Answer);

            Assert.That(map.TryGetValue(Kind, out var done) && done.TryGetBoolean(out _), Is.True, $"the answer does not say whether it {Kind}");

            return (done.AsBoolean(),
                    map.TryGetValue("reason", out var reason) ? reason.AsText() : null);

        }

        #endregion


        #region (private class) HCEPhone

        /// <summary>
        /// A phone that emulates a card of the ticket application: it answers
        /// SELECT with its version and nonce, takes the challenge in command
        /// chaining, hands over the map its owner makes for that challenge in
        /// response chaining - 256 bytes at a time, "61 xx" -, and takes the
        /// answer. It may know no such application, or leave the field at a
        /// command.
        /// </summary>
        private sealed class HCEPhone(Func<Byte[], Byte[]>  MapFor,
                                      Boolean               ExtendedLength  = false,
                                      Boolean               HasApplication  = true,
                                      Byte?                 LeavesAt        = null) : INFCCard
        {

            private readonly List<Byte>  incoming = [];
            private          Byte[]      outgoing = [];
            private          Int32       sent;

            public Boolean               ExtendedLength  { get; }      = ExtendedLength;
            public List<Byte[]>          Commands        { get; }      = [];
            public Byte[]                Nonce           { get; }      = RandomNumberGenerator.GetBytes(16);
            public Byte[]?               SignedChallenge { get; private set; }
            public StationChallenge?     Challenge       { get; private set; }
            public Byte[]?               Answer          { get; private set; }

            public Task<Byte[]> TransmitAsync(Byte[] Command, CancellationToken CancellationToken = default)
            {

                Commands.Add(Command);

                if (LeavesAt == Command[1])
                    throw new IOException("The phone left the field.");

                switch (Command[1])
                {

                    case 0xA4:
                        if (!HasApplication || !Data(Command).SequenceEqual(TicketTransport.NFCApplication))
                            return Task.FromResult<Byte[]>([ 0x6A, 0x82 ]);
                        return Task.FromResult<Byte[]>([ .. CBORValue.FromMap([ new ("v", 1L), new ("nonce", Nonce) ]).ToByteArray(), 0x90, 0x00 ]);

                    case TicketTransport.Challenge:
                    case TicketTransport.Result:
                        Assert.That(Command[0] & ~TicketTransport.ChainingBit, Is.EqualTo(TicketTransport.ProprietaryClass), "a command of the application is of the class 80");
                        incoming.AddRange(Data(Command));
                        if ((Command[0] & TicketTransport.ChainingBit) == 0)
                        {
                            if (Command[1] == TicketTransport.Challenge)
                            {
                                SignedChallenge = [.. incoming];
                                Assert.That(StationChallenge.TryParse(SignedChallenge, out var challenge, out var error), Is.True, error);
                                Challenge = challenge;
                            }
                            else
                                Answer = [.. incoming];
                            incoming.Clear();
                        }
                        return Task.FromResult<Byte[]>([ 0x90, 0x00 ]);

                    case TicketTransport.GetTicket:
                        outgoing  = MapFor(Challenge!.Challenge);
                        sent      = 0;
                        return Task.FromResult(Next());

                    case TicketTransport.GetResponse:
                        return Task.FromResult(Next());

                    default:
                        return Task.FromResult<Byte[]>([ 0x6D, 0x00 ]);

                }

            }

            /// <summary>
            /// The data of a command: of a short APDU behind its Lc, of an
            /// extended one behind its three bytes of length.
            /// </summary>
            private static Byte[] Data(Byte[] Command)

                => Command.Length <= 5
                       ? []
                       : Command[4] == 0 && Command.Length > 7
                             ? Command[7..(7 + ((Command[5] << 8) | Command[6]))]
                             : Command[5..(5 + Command[4])];

            private Byte[] Next()
            {

                var most   = ExtendedLength ? 65536 : 256;
                var piece  = outgoing.Skip(sent).Take(most).ToArray();
                sent      += piece.Length;
                var left   = outgoing.Length - sent;

                return left == 0
                           ? [ .. piece, 0x90, 0x00 ]
                           : [ .. piece, 0x61, (Byte) Math.Min(left, 256) ];

            }

        }

        #endregion

        #region (private class) BLEPhone

        /// <summary>
        /// A phone connected to the station's GATT service, with the given MTU:
        /// what the station indicates, per characteristic.
        /// </summary>
        private sealed class BLEPhone(Int32 MTU) : IBLEConnection
        {

            private readonly Channel<(Guid Characteristic, Byte[] Value)> indicated = Channel.CreateUnbounded<(Guid, Byte[])>();

            public Int32 MTU { get; } = MTU;

            public Byte[] Nonce { get; set; } = RandomNumberGenerator.GetBytes(16);

            public Task IndicateAsync(Guid Characteristic, Byte[] Value, CancellationToken CancellationToken = default)
            {
                Assert.That(Value.Length, Is.LessThanOrEqualTo(MTU - 3), "an indication longer than the MTU less three bytes");
                indicated.Writer.TryWrite((Characteristic, Value));
                return Task.CompletedTask;
            }

            /// <summary>
            /// The value the station indicates next, framed - put together from
            /// its pieces, all of the given characteristic.
            /// </summary>
            public async Task<Byte[]> ReceiveAsync(Guid Characteristic)
            {

                using var patience  = new CancellationTokenSource(TalkingToTheCSMSTests.Patience);
                var received        = new List<Byte>();

                while (received.Count < 4 || received.Count - 4 < BinaryPrimitives.ReadUInt32BigEndian([.. received.Take(4)]))
                {
                    var (characteristic, value) = await indicated.Reader.ReadAsync(patience.Token);
                    Assert.That(characteristic, Is.EqualTo(Characteristic), "indicated on another characteristic");
                    received.AddRange(value);
                }

                Assert.That(received.Count - 4, Is.EqualTo(BinaryPrimitives.ReadUInt32BigEndian([.. received.Take(4)])), "more indicated than the length says");

                return [.. received.Skip(4)];

            }

            /// <summary>
            /// Whether nothing more was indicated.
            /// </summary>
            public Boolean NothingIndicated
                => !indicated.Reader.TryPeek(out _);

            /// <summary>
            /// The map in the pieces it is written in: of the MTU less three
            /// bytes, the first beginning with its length.
            /// </summary>
            public IReadOnlyList<Byte[]> Pieces(Byte[] Map)
            {
                var framed = new Byte[4 + Map.Length];
                BinaryPrimitives.WriteUInt32BigEndian(framed, (UInt32) Map.Length);
                Map.CopyTo(framed, 4);
                return framed.Chunk(MTU - 3).ToArray();
            }

        }

        #endregion

        #region (private) ChallengeOverBLE(Service, Phone) / SendOverBLE(Service, Phone, Map)

        private static async Task<StationChallenge> ChallengeOverBLE(BLETicketService  Service,
                                                                     BLEPhone          Phone)
        {

            Phone.Nonce = RandomNumberGenerator.GetBytes(16);

            Assert.That(Service.Write(Phone, TicketTransport.BLEChallenge, Phone.Nonce), Is.EqualTo(BLEWriteStatus.Success));

            var signed = await Phone.ReceiveAsync(TicketTransport.BLEChallenge);

            Assert.That(StationChallenge.TryParse(signed, out var challenge, out var error), Is.True, error);
            Assert.That(challenge!.Answers(Phone.Nonce), Is.True, "the challenge answers another nonce");

            return challenge;

        }

        private static async Task<Byte[]> SendOverBLE(BLETicketService  Service,
                                                      BLEPhone          Phone,
                                                      Byte[]            Map)
        {

            foreach (var piece in Phone.Pieces(Map))
                Assert.That(Service.Write(Phone, TicketTransport.BLERequest, piece), Is.EqualTo(BLEWriteStatus.Success));

            return await Phone.ReceiveAsync(TicketTransport.BLEResult);

        }

        #endregion


        #region NFC_APhoneStartsACharge_AndStopsIt()

        /// <summary>
        /// A phone held to the reader: SELECT gives its nonce, the challenge
        /// answers it - signed, with the station's id and its four EVSEs - and
        /// goes in command chaining, the map of some 0.7 KB comes in response
        /// chaining, and the answer is "started". Held to the reader again
        /// with a stop request of version 2 for a new challenge, the charge is
        /// stopped, as Local; a third time, it is over already: NotCharging.
        /// </summary>
        [Test]
        public async Task NFC_APhoneStartsACharge_AndStopsIt()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket   = MakeTicket();
            var reader   = new NFCTicketReader(Station);
            Byte[]? start = null;

            var phone    = new HCEPhone(challenge => Map(ticket, "start", start = StartOf(ticket, challenge)));
            var started  = await reader.ExchangeAsync(phone);

            Assert.That(started.Outcome,                Is.EqualTo(NFCTicketOutcome.Answered), started.ToString());
            Assert.That(started.Exchange?.Start?.Started, Is.True,                             started.ToString());
            Assert.That(Answer(phone.Answer!),          Is.EqualTo((true, (String?) null)));

            Assert.Multiple(() => {

                Assert.That(phone.Challenge!.Station,         Is.EqualTo(StationId));
                Assert.That(phone.Challenge.EVSEs,            Is.EqualTo(new[] { "DE*GEF*E2*1", "DE*GEF*E2*2", "DE*GEF*E2*3", "DE*GEF*E2*4" }));
                Assert.That(phone.Challenge.Answers(phone.Nonce), Is.True, "the challenge answers another nonce");

                var commands = phone.Commands.Select(command => $"{command[0]:X2} {command[1]:X2}").ToArray();

                Assert.That(phone.SignedChallenge!.Length,    Is.GreaterThan(255), "the challenge fits one short APDU: no command chaining was asked of the station");
                Assert.That(commands[0],                      Is.EqualTo("00 A4"));
                Assert.That(commands[1],                      Is.EqualTo("90 10"), "the first piece of the challenge is chained");
                Assert.That(commands.Count(command => command == "80 10"), Is.EqualTo(1), "the challenge's last piece is not chained");
                Assert.That(commands.Count(command => command == "80 20"), Is.EqualTo(1));
                Assert.That(commands.Count(command => command == "00 C0"), Is.EqualTo((Map(ticket, "start", start!).Length - 1) / 256), "GET RESPONSE as often as 61 xx said");
                Assert.That(commands[^1],                     Is.EqualTo("80 30"));

                Assert.That(phone.Commands.All(command => command.Length <= 5 + 255 + 1), Is.True, "a command longer than a short APDU");

                Assert.That(Station.Transactions.All.Single().Token, Is.EqualTo(ticket.IdToken));
                Assert.That(Station.Transactions.All.Single().Ticket?.StartRequest, Is.EqualTo(Convert.ToBase64String(start!)));

            });

            // Again, to stop it.
            var stopper  = new HCEPhone(challenge => Map(ticket, "stop", StopOf(ticket, start!, challenge)));
            var stopped  = await reader.ExchangeAsync(stopper);

            Assert.That(stopped.Outcome,                Is.EqualTo(NFCTicketOutcome.Answered), stopped.ToString());
            Assert.That(stopped.Exchange?.Stop?.Stopped, Is.True,                              stopped.ToString());
            Assert.That(Answer(stopper.Answer!, "stopped"), Is.EqualTo((true, (String?) null)));

            // Told to no back end, the transaction is let go of at its end.
            Assert.That(await Within(() => Station.Transactions.All.Count == 0), Is.True, "the charge was not ended");
            Assert.That(Station.EVSEsNow().Single(evse => evse.EVSE.Id == 1).Session, Is.Null);
            Assert.That(Station.Log.Recent(500).Any(entry => entry.Message.Contains("was stopped by its phone")), Is.True);

            // And once more: over already.
            var late     = new HCEPhone(challenge => Map(ticket, "stop", StopOf(ticket, start!, challenge)));
            await reader.ExchangeAsync(late);

            Assert.That(Answer(late.Answer!, "stopped"), Is.EqualTo((false, "NotCharging")));

        }

        #endregion

        #region NFC_OfExtendedLength_OneAPDUEach()

        /// <summary>
        /// A reader of extended length: the challenge goes in one APDU, the map
        /// comes in one.
        /// </summary>
        [Test]
        public async Task NFC_OfExtendedLength_OneAPDUEach()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket   = MakeTicket();
            var phone    = new HCEPhone(challenge => Map(ticket, "start", StartOf(ticket, challenge)), ExtendedLength: true);
            var started  = await new NFCTicketReader(Station).ExchangeAsync(phone);

            Assert.That(started.Exchange?.Start?.Started, Is.True, started.ToString());

            Assert.That(phone.Commands.Select(command => $"{command[0]:X2} {command[1]:X2}"),
                        Is.EqualTo(new[] { "00 A4", "80 10", "80 20", "80 30" }));

            Assert.That(phone.Commands[1][4], Is.Zero, "the challenge is not in an APDU of extended length");

        }

        #endregion

        #region NFC_AnOrdinaryCard_IsLeftAlone()

        /// <summary>
        /// A card that does not know the ticket application - an ordinary
        /// card, or a phone without the app - is sent the SELECT and nothing
        /// more, and no challenge is made for it.
        /// </summary>
        [Test]
        public async Task NFC_AnOrdinaryCard_IsLeftAlone()
        {

            var card      = new HCEPhone(_ => throw new AssertionException("an ordinary card was asked for a ticket"), HasApplication: false);
            var exchange  = await new NFCTicketReader(Station).ExchangeAsync(card);

            Assert.That(exchange.Outcome,  Is.EqualTo(NFCTicketOutcome.NoTicketApplication), exchange.ToString());
            Assert.That(card.Commands,     Has.Count.EqualTo(1));
            Assert.That(exchange.Why,      Does.Contain("6A 82"));

        }

        #endregion

        #region NFC_APhoneTakenAway_LeavesNoChallenge()

        /// <summary>
        /// A phone taken away before it handed over its map: the challenge of
        /// that field goes with it, and a start request for it, handed over
        /// later, is refused as BadChallenge.
        /// </summary>
        [Test]
        public async Task NFC_APhoneTakenAway_LeavesNoChallenge()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket    = MakeTicket();
            var phone     = new HCEPhone(_ => [], LeavesAt: TicketTransport.GetTicket);
            var exchange  = await new NFCTicketReader(Station).ExchangeAsync(phone);

            Assert.That(exchange.Outcome, Is.EqualTo(NFCTicketOutcome.BrokenOff), exchange.ToString());

            var challenge = phone.Challenge!.Challenge;
            var refused   = Station.TryStartOnTicket(challenge, ticket.Bytes, StartOf(ticket, challenge));

            Assert.That(refused.Reason,                             Is.EqualTo(TicketRefusal.BadChallenge), refused.ToString());
            Assert.That(Station.WasStartedOn(ticket.Payload.Id),    Is.False);

        }

        #endregion

        #region NFC_AndBLE_WithoutAStationId_NoChallenge()

        /// <summary>
        /// A station without an id in the roaming networks signs no challenge:
        /// over NFC it sends no CHALLENGE, over BLE the nonce's write is
        /// answered with the application error 0x80, and nothing is indicated.
        /// </summary>
        [Test]
        public async Task NFC_AndBLE_WithoutAStationId_NoChallenge()
        {

            var directory  = TestStations.TemporaryDirectory("tickets-transport-noid");
            var nobody     = TestStations.New(directory, ConfigurationOf(null), Clock: clock);

            try
            {

                var phone     = new HCEPhone(_ => throw new AssertionException("a station without an id asked for a ticket"));
                var exchange  = await new NFCTicketReader(nobody).ExchangeAsync(phone);

                Assert.That(exchange.Outcome,   Is.EqualTo(NFCTicketOutcome.NoChallenge), exchange.ToString());
                Assert.That(exchange.Why,       Does.Contain("stationId"));
                Assert.That(phone.Commands,     Has.Count.EqualTo(1), "more than the SELECT was sent");

                var service   = new BLETicketService(nobody);
                var central   = new BLEPhone(247);

                Assert.That(service.Write(central, TicketTransport.BLEChallenge, central.Nonce), Is.EqualTo(BLEWriteStatus.NoChallenge));

                await Task.Delay(100);

                Assert.That(central.NothingIndicated, Is.True);

            }
            finally
            {
                await nobody.DisposeAsync();
                TestStations.Remove(directory);
            }

        }

        #endregion


        #region BLE_APhoneStartsACharge_AndStopsIt_AtTheSmallestMTU()

        /// <summary>
        /// A phone of BLE 4.0, MTU 23: the challenge comes indicated in pieces
        /// of 20 bytes, framed; the map goes in writes of 20 bytes, its length
        /// first; the answer comes indicated on Result. With a new nonce and a
        /// stop request of version 2 the charge is stopped.
        /// </summary>
        [Test]
        public async Task BLE_APhoneStartsACharge_AndStopsIt_AtTheSmallestMTU()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket     = MakeTicket();
            var service    = new BLETicketService(Station);
            var phone      = new BLEPhone(23);

            service.Connect(phone);

            var challenge  = await ChallengeOverBLE(service, phone);

            Assert.That(challenge.Station, Is.EqualTo(StationId));

            var start      = StartOf(ticket, challenge.Challenge, EVSE2);
            var answer     = await SendOverBLE(service, phone, Map(ticket, "start", start));

            Assert.That(Answer(answer), Is.EqualTo((true, (String?) null)));
            Assert.That(Station.Transactions.All.Single().EVSE, Is.EqualTo(2));

            var again      = await ChallengeOverBLE(service, phone);
            var stopped    = await SendOverBLE(service, phone, Map(ticket, "stop", StopOf(ticket, start, again.Challenge)));

            Assert.That(Answer(stopped, "stopped"), Is.EqualTo((true, (String?) null)));
            Assert.That(await Within(() => Station.Transactions.All.Count == 0), Is.True, "the charge was not ended");

            service.Disconnect(phone);

            Assert.That(service.Connected, Is.Zero);

        }

        #endregion

        #region BLE_ANewNonceOrTheConnectionsEnd_LetsGoOfTheChallenge()

        /// <summary>
        /// A connection holds one challenge: a new nonce takes the place of the
        /// one before, and the connection's end lets go of it - a start request
        /// for either is refused as BadChallenge.
        /// </summary>
        [Test]
        public async Task BLE_ANewNonceOrTheConnectionsEnd_LetsGoOfTheChallenge()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket   = MakeTicket();
            var service  = new BLETicketService(Station);
            var phone    = new BLEPhone(247);

            var first    = await ChallengeOverBLE(service, phone);
            var second   = await ChallengeOverBLE(service, phone);

            Assert.That(Station.TryStartOnTicket(first.Challenge, ticket.Bytes, StartOf(ticket, first.Challenge)).Reason,
                        Is.EqualTo(TicketRefusal.BadChallenge), "the challenge before the new nonce");

            service.Disconnect(phone);

            Assert.That(Station.TryStartOnTicket(second.Challenge, ticket.Bytes, StartOf(ticket, second.Challenge)).Reason,
                        Is.EqualTo(TicketRefusal.BadChallenge), "the challenge of a connection that ended");

            Assert.That(Station.WasStartedOn(ticket.Payload.Id), Is.False);

        }

        #endregion

        #region BLE_WritesItDoesNotTake()

        /// <summary>
        /// A nonce that is not 16 bytes, a map longer than 64 KiB, pieces that
        /// hold more than the length says, and a write to Result are answered
        /// with ATT errors; a map that is no map is answered as a ticket that
        /// cannot be read.
        /// </summary>
        [Test]
        public async Task BLE_WritesItDoesNotTake()
        {

            var service  = new BLETicketService(Station);
            var phone    = new BLEPhone(247);

            Assert.Multiple(() => {

                Assert.That(service.Write(phone, TicketTransport.BLEChallenge, new Byte[15]),                     Is.EqualTo(BLEWriteStatus.InvalidAttributeValueLength));
                Assert.That(service.Write(phone, TicketTransport.BLEResult,    new Byte[4]),                      Is.EqualTo(BLEWriteStatus.WriteNotPermitted));
                Assert.That(service.Write(phone, TicketTransport.BLERequest,   [ 0x00, 0x01, 0x00, 0x01, 0xA0 ]), Is.EqualTo(BLEWriteStatus.InvalidAttributeValueLength), "a map of 64 KiB and a byte");
                Assert.That(service.Write(phone, TicketTransport.BLERequest,   [ 0x00, 0x00, 0x00, 0x00 ]),       Is.EqualTo(BLEWriteStatus.InvalidAttributeValueLength), "a map of nothing");
                Assert.That(service.Write(phone, TicketTransport.BLERequest,   [ 0x00, 0x00, 0x00, 0x01, 0xA0, 0xA0 ]), Is.EqualTo(BLEWriteStatus.InvalidAttributeValueLength), "more than the length says");

            });

            Assert.That(phone.NothingIndicated, Is.True);

            // Rubbish, of the length it says: a ticket that cannot be read.
            var answer = await SendOverBLE(service, phone, [ 0x01, 0x02, 0x03 ]);

            Assert.That(Answer(answer), Is.EqualTo((false, "BadSignature")));

        }

        #endregion


        #region AStop_IsTheTicketKeys_ForItsStart_WithItsChallenge()

        /// <summary>
        /// A stop is refused as BadStartRequest for a ticket this station
        /// started nothing on and for a start it was not started by, as
        /// BadSignature where another key signed it, as BadChallenge without
        /// the challenge just given - and the charge runs on; the right one
        /// stops it.
        /// </summary>
        [Test]
        public async Task AStop_IsTheTicketKeys_ForItsStart_WithItsChallenge()
        {

            issuer = MakeIssuer();
            HoldTickets(Station);

            var ticket     = MakeTicket();
            var challenge  = Station.IssueTicketChallenge();
            var start      = StartOf(ticket, challenge.Value);

            Assert.That(Station.TryStartOnTicket(challenge.Value, ticket.Bytes, start).Started, Is.True);

            TicketStop Stop(Ticket Ticket, Func<Byte[], Byte[]> Request)
            {
                var given = Station.IssueTicketChallenge();
                return Station.TryStopOnTicket(given.Value, Ticket.Bytes, Request(given.Value));
            }

            var other = MakeTicket();

            Assert.Multiple(() => {

                Assert.That(Stop(other,  given => StopOf(other,  start, given)).Reason,                         Is.EqualTo(TicketStopRefusal.BadStartRequest), "a ticket started on nowhere here");
                Assert.That(Stop(ticket, given => StopOf(ticket, StartOf(ticket, given), given)).Reason,       Is.EqualTo(TicketStopRefusal.BadStartRequest), "another start");
                Assert.That(Stop(ticket, given => StopOf(ticket, start, given, other.Key)).Reason,              Is.EqualTo(TicketStopRefusal.BadSignature),    "another key");
                Assert.That(Stop(ticket, given => StopOf(ticket, start, RandomNumberGenerator.GetBytes(16))).Reason, Is.EqualTo(TicketStopRefusal.BadChallenge), "another challenge");
                Assert.That(Stop(ticket, given => [ 0xA0 ]).Reason,                                              Is.EqualTo(TicketStopRefusal.BadStartRequest), "no stop request");

                var stale = Station.IssueTicketChallenge();
                clock.Now += ChargingStation.TicketChallengeLifetime + TimeSpan.FromSeconds(1);

                Assert.That(Station.TryStopOnTicket(stale.Value, ticket.Bytes, StopOf(ticket, start, stale.Value)).Reason,
                            Is.EqualTo(TicketStopRefusal.BadChallenge), "a challenge over");

            });

            Assert.That(Station.Transactions.All.Single().IsRunning, Is.True, "a refused stop stopped the charge");

            var stopped = Stop(ticket, given => StopOf(ticket, start, given));

            Assert.That(stopped.Stopped, Is.True, stopped.ToString());
            Assert.That(stopped.ToAnswer(), Is.EqualTo(CBORValue.FromMap([ new ("stopped", true) ]).ToByteArray()));

            await Task.CompletedTask;

        }

        #endregion


        #region (private static) Within(Condition)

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

    }

}
