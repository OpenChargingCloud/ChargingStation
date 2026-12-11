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

using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.WWCP.Node.Configuration;

using cloud.charging.open.ChargingStation.Configuration;
using cloud.charging.open.ChargingStation.Meters;

using cloud.charging.open.protocols.WWCP.Node.Modbus;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// The energy meter of each EVSE that is configured to have one read: a
    /// SunSpec meter over Modbus/TLS, read once a second while the station runs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// How each is read is the "meters" section's - see
    /// <see cref="MeterConfiguration"/>: where, whom it is believed to be, and
    /// whom this station is to it to read and to write.
    /// </para>
    /// <para>
    /// The meters are read as every node reads its meters, by their ids (see
    /// WWCPNode.NodeMeters.cs in WWCP_Node): the meter of an EVSE is the meter
    /// whose id is the EVSE's number, "1", "2" and so on (white paper "Secure
    /// Modbus", section 9.7.3). What is the station's is the EVSE a meter is
    /// of, what it signs a session with, and that its reader signs sessions.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        private MetersConfiguration  metersFile  = MetersConfiguration.Empty;

        #endregion

        #region Properties

        /// <summary>
        /// The meter of each EVSE that has one read, by the EVSE's id.
        /// </summary>
        public IReadOnlyDictionary<Byte, EVSEMeter> Meters

            => MeterReaders.Values.OfType<EVSEMeter>().
                                   ToDictionary(meter => meter.EVSE);

        /// <summary>
        /// How each EVSE's meter is configured to be read.
        /// </summary>
        public MetersConfiguration MetersFile
            => metersFile;

        #endregion


        #region MeterOf(EVSE) / IdentityFor(EVSE, Operation)

        /// <summary>
        /// The meter of the given EVSE, where it is read.
        /// </summary>
        public EVSEMeter? MeterOf(Byte EVSE)

            => MeterReaderOf(MeterIdOf(EVSE)) as EVSEMeter;

        /// <summary>
        /// Whom this station is to the meter of an EVSE for a read or a write,
        /// right now - or why it is nobody (see <see cref="WWCPNode.MeterIdentityFor"/>).
        /// </summary>
        public IdentityChoice IdentityFor(Byte             EVSE,
                                          ModbusOperation  Operation)

            => MeterIdentityOf(MeterIdOf(EVSE), Operation);

        #endregion

        #region (private static) MeterIdOf(EVSE) / EVSEOfMeter(Id)

        /// <summary>
        /// The id of the meter of an EVSE: its number.
        /// </summary>
        private static String MeterIdOf(Byte EVSE)

            => EVSE.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// The EVSE a meter is of, by its id; null for an id that is no EVSE's.
        /// </summary>
        private static Byte? EVSEOfMeter(String Id)

            => Byte.TryParse(Id, NumberStyles.None, CultureInfo.InvariantCulture, out var evse)
                   ? evse
                   : null;

        #endregion


        #region What the station says of its meters (WWCPNode.NodeMeters.cs)

        /// <summary>
        /// The meter of every EVSE that has one configured, in the order of the
        /// EVSEs.
        /// </summary>
        protected override IReadOnlyList<(String Id, MeterSettings Settings)> ConfiguredMeters()
        {

            var file = metersFile;

            return [.. EVSEs.Select (evse  => file.MeterOf(evse.Id)).
                             OfType<MeterConfiguration>().
                             Select (meter => (MeterIdOf(meter.EVSE), meter.Settings))];

        }

        /// <summary>
        /// Every EVSE is where a meter may be read, whether one is or not.
        /// </summary>
        public override IReadOnlyList<String> MeterSlots()

            => [.. EVSEs.Select(evse => MeterIdOf(evse.Id))];

        protected override String AboutMeter(String Id)

            => EVSEOfMeter(Id) is Byte evse
                   ? V2GLabelOf(evse)
                   : base.AboutMeter(Id);

        protected override String TheMeter(String Id)

            => EVSEOfMeter(Id) is Byte evse
                   ? $"the meter of {V2GLabelOf(evse)}"
                   : base.TheMeter(Id);

        /// <summary>
        /// A meter as a security event names it: the EVSEs it is the meter of,
        /// and where it is - "EVSE 1 (10.0.0.5:802)" (white paper "Secure
        /// Modbus", section 9.3).
        /// </summary>
        protected override String DescribeMeterServer(IReadOnlyList<String>  Ids,
                                                      String                 Server)

            => Ids.Count switch {
                   0  => Server,
                   1  => $"EVSE {Ids[0]} ({Server})",
                   _  => $"EVSEs {String.Join(", ", Ids)} ({Server})"
               };

        /// <summary>
        /// The meter of an EVSE is read by an <see cref="EVSEMeter"/>, which
        /// signs the EVSE's sessions as well.
        /// </summary>
        protected override MeterReader NewMeterReader(String                                                                Id,
                                                      MeterEndpoint                                                         Endpoint,
                                                      String                                                                About,
                                                      Func<ModbusOperation, IdentityChoice>                                 IdentityFor,
                                                      Func<X509Certificate2?, X509Chain?, SslPolicyErrors, MeterJudgement>  Judge,
                                                      TimeSpan?                                                             StaleAfter)

            => new EVSEMeter(EVSEOfMeter(Id) ?? throw new ArgumentException($"'{Id}' is the number of no EVSE.", nameof(Id)),
                             Endpoint,
                             About,
                             IdentityFor,
                             Judge,
                             Log,
                             TimeProvider,
                             MeterReadInterval,
                             MeterRetryInterval,
                             NameResolver,
                             ExchangeOverTheMeterConnection,
                             StaleAfter);

        /// <summary>
        /// A pin learned on first use goes into the meter's entry of the
        /// "meters" section, as a pin somebody typed would.
        /// </summary>
        protected override Boolean TryKeepMeterPins(String       Id,
                                                    ServerPins   Pins,
                                                    out String?  Error)
        {

            if (EVSEOfMeter(Id) is not Byte evse || metersFile.MeterOf(evse) is not MeterConfiguration meter)
            {
                Error = $"No meter is read at EVSE {Id}.";
                return false;
            }

            var changed = metersFile.With(evse, meter with { Pins = Pins });

            if (!ConfigFile.TryReplaceSection(MetersConfiguration.SectionName, changed.ToJSON(), out Error))
                return false;

            metersFile = changed;
            return true;

        }

        /// <summary>
        /// A meter of the station is shown with its EVSE, by its id and its
        /// label, and with what it signed.
        /// </summary>
        protected override void DecorateMeterStatus(String   Id,
                                                    JObject  Status)
        {

            if (EVSEOfMeter(Id) is not Byte evse)
                return;

            Status.AddFirst(new JProperty("label", EVSEs.FirstOrDefault(candidate => candidate.Id == evse)?.PhysicalReference ?? Id));
            Status.AddFirst(new JProperty("evse",  evse));

            Status["signed"] = SignedSessionSummary(evse);

        }

        /// <summary>
        /// Stop reading every meter - what a station does when it stops: its
        /// sampling and signing first.
        /// </summary>
        protected override async Task EndTheMeters()
        {

            StopAllSampling();

            await StopSigning();

            await base.EndTheMeters();

        }

        #endregion


        #region AskMeter(EVSE, Request, CancellationToken)

        /// <summary>
        /// Ask the meter of an EVSE one Modbus request, as the identity this
        /// station is to it for what the request does - see <see cref="MeterReader.Ask"/>.
        /// </summary>
        /// <returns>What came back; null where no meter is read at that EVSE.</returns>
        public Task<JObject>? AskMeter(Byte               EVSE,
                                       ModbusRequest      Request,
                                       CancellationToken  CancellationToken = default)

            => MeterOf(EVSE)?.Ask(Request, CancellationToken);

        #endregion

        #region (private) MeasuredPower_kW(EVSE)

        /// <summary>
        /// What the meter of an EVSE measures it delivering right now, in kW;
        /// null where it has no meter read, or none read recently.
        /// </summary>
        private Decimal? MeasuredPower_kW(Byte EVSE)

            => MeterOf(EVSE)?.Reading?.Power_W.All is Decimal watts
                   ? Math.Round(watts / 1000m, 1)
                   : null;

        #endregion

    }

}
