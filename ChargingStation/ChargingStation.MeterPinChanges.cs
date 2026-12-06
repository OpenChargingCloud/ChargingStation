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

using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.Connections;

using cloud.charging.open.ChargingStation.Configuration;

using ChangeOrigin = cloud.charging.open.protocols.WWCP.Node.ChangeOrigin;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// A change of what the certificate of a meter is held to that the CSMS
    /// did not make itself is told to it as ReconfigurationOfSecurityParameters,
    /// naming the EVSE and who made it (white paper "Secure Modbus", section
    /// 9.1): on the meters page, on the connections page for a meter read over
    /// wss://, and by hand in a file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The configuration file and the file of the connections are read at a
    /// start; the configuration file is taken over again by a save of a meter
    /// on the page or over OCPP. What a hand changed in them is found by what
    /// the station last held each meter to, kept between starts beside the
    /// configuration file: a meter held to something else than that is told
    /// as the file's, unless the change was made by somebody who said so. A
    /// connection store that reads its file again tells what it found changed
    /// itself, as the file's (ConnectionStore.OnServerPinsChanged).
    /// </para>
    /// <para>
    /// Only a meter that is still the same server - its host and port over
    /// Modbus/TLS, the host of its connection over wss:// - is told: one read
    /// somewhere else now is another meter, not held to less. A pin learned on
    /// first use is told as learned (DeviceModelBridge.Events.cs), and a signed
    /// pin set by the node; both are only kept here.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// What the station last held the meter of each EVSE to, beside the
        /// configuration file.
        /// </summary>
        public const String HeldMetersFileName = "meters-held-to.json";

        private readonly Object                                                heldLock  = new ();

        /// <summary>
        /// What the meter of each EVSE read over TLS was last held to; null
        /// until the meters were started, and nothing is told before.
        /// </summary>
        private          Dictionary<Byte, (String Server, ServerPins? Pins)>?  heldMeters;

        #endregion


        #region (private) HeldMetersPath

        private String HeldMetersPath

            => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(ConfigFile.Path)) ?? ".",
                                      HeldMetersFileName);

        #endregion

        #region (private) MetersHeldNow()

        /// <summary>
        /// What the meter of each EVSE read over TLS is held to now.
        /// </summary>
        private Dictionary<Byte, (String Server, ServerPins? Pins)> MetersHeldNow()
        {

            var now = new Dictionary<Byte, (String Server, ServerPins? Pins)>();

            foreach (var evse in EVSEs)
                if (metersFile.MeterOf(evse.Id) is MeterConfiguration meter && JudgedAs(meter) is String server)
                    now[evse.Id] = (server, PinsOf(meter));

            return now;

        }

        #endregion

        #region (private) ReadHeldMeters() / SaveHeldMeters(Held)

        /// <summary>
        /// What the station held its meters to when it last wrote it down; null
        /// where it never did. A file that cannot be read costs the memory, and
        /// nothing is told from it.
        /// </summary>
        private Dictionary<Byte, (String Server, ServerPins? Pins)>? ReadHeldMeters()
        {

            var path = HeldMetersPath;

            if (!File.Exists(path))
                return null;

            try
            {

                var held = new Dictionary<Byte, (String Server, ServerPins? Pins)>();

                foreach (var entry in JArray.Parse(File.ReadAllText(path)).OfType<JObject>())
                {

                    if (entry.Value<Byte?>("evse") is not Byte evse || entry.Value<String>("server") is not String server)
                        continue;

                    if (!ServerPins.TryParse(entry, $"{HeldMetersFileName}[evse {evse}]", out var pins, out var error))
                    {
                        Log.Warning($"'{path}': {error}", "meter", "security");
                        continue;
                    }

                    held[evse] = (server, pins);

                }

                return held;

            }
            catch (Exception e)
            {
                Log.Warning($"What the meters were held to could not be read from '{path}', so no change of it made in a file can be told: {e.Message}", "meter", "security");
                return null;
            }

        }

        private void SaveHeldMeters(Dictionary<Byte, (String Server, ServerPins? Pins)> Held)
        {

            var json = new JArray();

            foreach (var (evse, (server, pins)) in Held.OrderBy(entry => entry.Key))
            {

                var entry = new JObject(new JProperty("evse",    evse),
                                        new JProperty("server",  server));

                pins?.WriteInto(entry);

                json.Add(entry);

            }

            // Written beside it and put in its place, so that a station
            // stopped halfway leaves the file it had, and not half of one.
            var path       = HeldMetersPath;
            var writing    = path + ".writing";

            try
            {
                File.WriteAllText(writing, json.ToString());
                File.Move(writing, path, overwrite: true);
            }
            catch (Exception e)
            {
                Log.Warning($"What the meters are held to could not be written to '{HeldMetersPath}': {e.Message}", "meter", "security");
            }

        }

        #endregion

        #region (private) StartFollowingWhatTheMetersAreHeldTo()

        /// <summary>
        /// At a start: what the file holds a meter to now that it did not hold
        /// it to when the station last ran was changed in the file.
        /// </summary>
        private void StartFollowingWhatTheMetersAreHeldTo()
        {

            Connections.OnServerPinsChanged  += WhenAConnectionsPinsChanged;
            Connections.OnConnectionsChanged += () => TellWhatTheMetersAreHeldTo(null);

            lock (heldLock)
            {
                heldMeters = ReadHeldMeters() ?? MetersHeldNow();
                TellWhatTheMetersAreHeldTo(_ => ChangeOrigin.File, Starting: true);
            }

        }

        #endregion

        #region (private) TellWhatTheMetersAreHeldTo(OriginOf, Starting = false)

        /// <summary>
        /// Tell the CSMS of every meter held to something else than it was last
        /// held to, with who changed it, and keep what they are held to now.
        /// </summary>
        /// <param name="OriginOf">Who changed what the meter of an EVSE is held to, or null to keep it and tell nothing: a change somebody already told.</param>
        /// <param name="Starting">Whether the meters are just being started: nothing is told before.</param>
        private void TellWhatTheMetersAreHeldTo(Func<Byte, String?>?  OriginOf,
                                                Boolean               Starting   = false)
        {

            var told = new List<(String Server, ServerPins? Pins, String? Origin)>();

            lock (heldLock)
            {

                if (heldMeters is null)
                    return;

                var now = MetersHeldNow();

                if (OriginOf is not null)
                    foreach (var (evse, (server, pins)) in now)
                        if (heldMeters.TryGetValue(evse, out var was) &&
                            was.Server == server &&
                            !(was.Pins ?? ServerPins.None).SameAs(pins) &&
                            OriginOf(evse) is var origin &&
                            IsToBeTold(origin) &&
                            !told.Any(one => one.Server == server && one.Origin == origin))
                        {
                            told.Add((server, pins, origin));
                        }

                var changed = Starting ||
                              now.Count != heldMeters.Count ||
                              now.Any(entry => !heldMeters.TryGetValue(entry.Key, out var was) ||
                                               was.Server != entry.Value.Server ||
                                               !(was.Pins ?? ServerPins.None).SameAs(entry.Value.Pins));

                heldMeters = now;

                if (changed)
                    SaveHeldMeters(now);

            }

            foreach (var (server, pins, origin) in told)
                MeterSecurityEvent("ReconfigurationOfSecurityParameters",
                                   $"{DescribeServer(MeterCertificateUsage, server)}: held to {pins?.ToString() ?? "nothing"} (by {origin ?? "nobody said"})");

        }

        #endregion

        #region (private static) IsToBeTold(Origin)

        /// <summary>
        /// Whether a change is told to the CSMS: not one it made, and not a pin
        /// learned on first use, which is told as learned.
        /// </summary>
        private static Boolean IsToBeTold(String? Origin)

            => !ChangeOrigin.IsOCPP(Origin) && Origin != ChangeOrigin.TOFU;

        #endregion

        #region (private) WhenAConnectionsPinsChanged(Connection, Before, Origin)

        /// <summary>
        /// The pins of a connection were changed, with who changed them: told
        /// for the meters read over it, from what the connection says, before
        /// anything else of the station has kept the change.
        /// </summary>
        private void WhenAConnectionsPinsChanged(ConnectionEntry  Connection,
                                                 ServerPins?      Before,
                                                 String?          Origin)
        {

            if (Connection.ConnectionType != protocols.WWCP.Node.Connections.ConnectionType.EnergyMeter ||
                Connection.Inbound ||
                Connection.IsKeyPinned)
                return;

            var url    = Connection.URL.ToString();

            var server = EVSEs.Select(evse => metersFile.MeterOf(evse.Id)).
                               Where (meter => meter?.Endpoint.Over?.ToString() == url).
                               Select(JudgedAs).
                               FirstOrDefault(server => server is not null);

            if (server is not null && IsToBeTold(Origin) && heldMeters is not null)
                MeterSecurityEvent("ReconfigurationOfSecurityParameters",
                                   $"{DescribeServer(MeterCertificateUsage, server)}: held to {Connection.Pins?.ToString() ?? "nothing"} (by {Origin ?? "nobody said"})");

            TellWhatTheMetersAreHeldTo(null);

        }

        #endregion

    }

}
