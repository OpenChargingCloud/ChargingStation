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

using System.Security.Cryptography;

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
using org.GraphDefined.Vanaheimr.COSE;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// A ticket issuer of an EMSP, as a test holds one: its key, its
    /// certificate as PEM - what SetTicketIssuers gives a station -, and its
    /// kid, the SHA-256 of the certificate, as hex.
    /// </summary>
    public sealed record TestTicketIssuer(String                  EMSP,
                                          AsymmetricKeyParameter  PrivateKey,
                                          String                  PEM,
                                          String                  KeyIdHex);

    /// <summary>
    /// A charging ticket as an EMSP issues one: the COSE_Sign as it goes to a
    /// phone, what it says, and the private key of the ticket, which signs the
    /// start requests.
    /// </summary>
    public sealed record TestTicket(Byte[]                  Bytes,
                                    ChargingTicket          Payload,
                                    AsymmetricKeyParameter  Key)
    {

        /// <summary>
        /// The ticket's id as a station tells it: 32 hexadecimal characters.
        /// </summary>
        public String IdToken
            => OfflineTicketCheck.IdTokenOf(Payload.Id);

    }

    /// <summary>
    /// Charging tickets of the white paper "Charging Tickets" for tests: an
    /// issuer of ES256, a ticket of version 3 signed by its own key and the
    /// issuer, a start request of version 2, and a status list. Linked into
    /// other test projects - the interop tests of CSMSCLI - as TestStations.cs
    /// is.
    /// </summary>
    public static class TestTickets
    {

        private static readonly SecureRandom  random  = new ();
        private static          Int64         serial  = 1;

        #region MakeIssuer(EMSP, NotAfter = null)

        /// <summary>
        /// A ticket issuer of the given EMSP, of ES256, its certificate made by
        /// itself, good from a day ago until the given time - a year from now
        /// unless told.
        /// </summary>
        /// <param name="EMSP">The EMSP, e.g. "DE*GDF".</param>
        /// <param name="NotAfter">Until when its certificate is good.</param>
        public static TestTicketIssuer MakeIssuer(String           EMSP,
                                                  DateTimeOffset?  NotAfter   = null)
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

            return new TestTicketIssuer(EMSP,
                                        pair.Private,
                                        "-----BEGIN CERTIFICATE-----\n" +
                                        Convert.ToBase64String(der, Base64FormattingOptions.InsertLineBreaks) +
                                        "\n-----END CERTIFICATE-----\n",
                                        Convert.ToHexString(SHA256.HashData(der)));

        }

        #endregion

        #region MakeTicket(Issuer, Now, KW = null, Minutes = 120, KWh = 20)

        /// <summary>
        /// A ticket of the issuer's EMSP as it issues one: its own key of
        /// ES256, signed by that key and by the issuer; good from an hour
        /// before the given time for a week.
        /// </summary>
        /// <param name="Issuer">The issuer that signs it.</param>
        /// <param name="Now">The time it is issued at, as the station's clock has it.</param>
        /// <param name="KW">The power it allows at the most.</param>
        /// <param name="Minutes">How long a charge on it runs at the most.</param>
        /// <param name="KWh">How much energy a charge on it takes at the most.</param>
        public static TestTicket MakeTicket(TestTicketIssuer  Issuer,
                                            DateTimeOffset    Now,
                                            Decimal?          KW        = null,
                                            UInt32?           Minutes   = 120,
                                            Decimal?          KWh       = 20)
        {

            var generator  = new ECKeyPairGenerator("EC");
            generator.Init(new ECKeyGenerationParameters(SecObjectIdentifiers.SecP256r1, random));
            var pair       = generator.GenerateKeyPair();

            var payload    = new ChargingTicket(Id:          RandomNumberGenerator.GetBytes(16),
                                                EMSP:        Issuer.EMSP,
                                                Key:         COSEKey.From((ECPrivateKeyParameters) pair.Private).ToPublicCOSEKey(),
                                                NotBefore:   WholeSeconds(Now.AddHours(-1)),
                                                NotAfter:    WholeSeconds(Now.AddDays(7)),
                                                MaxKW:       KW,
                                                MaxMinutes:  Minutes,
                                                MaxKWh:      KWh,
                                                Version:     3);

            var message    = COSESign.Sign(payload.Encode(),
                                           pair.Private,
                                           ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, ChargingTicket.TicketKeyId),
                                           BodyProtectedHeader: ChargingTicket.BodyHeader).
                                      AddSignature(Issuer.PrivateKey,
                                                   ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, Convert.FromHexString(Issuer.KeyIdHex)));

            return new TestTicket(message.ToByteArray(), payload, pair.Private);

        }

        #endregion

        #region StartOf(Ticket, Challenge, EVSE, Now)

        /// <summary>
        /// A start request of version 2 for the given ticket at the given EVSE,
        /// with the given challenge, signed by the ticket's key at the given
        /// time.
        /// </summary>
        /// <param name="Ticket">The ticket.</param>
        /// <param name="Challenge">The challenge the station gave (IssueTicketChallenge).</param>
        /// <param name="EVSE">The EVSE id in the roaming networks, e.g. "DE*GEF*E2*1".</param>
        /// <param name="Now">When the phone signs it, as the station's clock has it.</param>
        public static Byte[] StartOf(TestTicket      Ticket,
                                     Byte[]          Challenge,
                                     String          EVSE,
                                     DateTimeOffset  Now)

            => COSESign.Sign(CBORValue.FromMap([
                                 new ("typ",        TicketRequest.StartType),
                                 new ("v",          2L),
                                 new ("ticket",     SHA256.HashData(Ticket.Bytes)),
                                 new ("evse",       EVSE),
                                 new ("at",         Now.ToUnixTimeSeconds()),
                                 new ("nonce",      RandomNumberGenerator.GetBytes(16)),
                                 new ("challenge",  Challenge)
                             ]).ToByteArray(),
                             Ticket.Key,
                             ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, ChargingTicket.TicketKeyId),
                             BodyProtectedHeader: new COSEHeaders((COSEHeaderLabel.ContentType, CBORValue.FromText(TicketRequest.StartContentType)))).ToByteArray();

        #endregion

        #region SignedList(Issuer, IssuedAt, params Revoked)

        /// <summary>
        /// A status list of the issuer's EMSP, signed by it at the given time
        /// - whole seconds -, believed for a day from then, with the given
        /// tickets revoked.
        /// </summary>
        /// <param name="Issuer">The issuer that signs it.</param>
        /// <param name="IssuedAt">When it was signed.</param>
        /// <param name="Revoked">The ids of the tickets revoked, 16 bytes each.</param>
        public static Byte[] SignedList(TestTicketIssuer  Issuer,
                                        DateTimeOffset    IssuedAt,
                                        params Byte[][]   Revoked)

            => COSESign.Sign(new TicketStatusList(Issuer.EMSP, IssuedAt, IssuedAt.AddDays(1), TicketStatusList.Sorted(Revoked)).Encode(),
                             Issuer.PrivateKey,
                             ChargingTicket.SignatureHeader(COSEAlgorithm.ES256, Convert.FromHexString(Issuer.KeyIdHex)),
                             BodyProtectedHeader: new COSEHeaders((COSEHeaderLabel.ContentType, CBORValue.FromText(TicketStatusList.ContentType)))).ToByteArray();

        #endregion

        #region WholeSeconds(Time)

        /// <summary>
        /// The given time in whole seconds, as CBOR carries it.
        /// </summary>
        public static DateTimeOffset WholeSeconds(DateTimeOffset Time)
            => DateTimeOffset.FromUnixTimeSeconds(Time.ToUnixTimeSeconds());

        #endregion

    }

}
