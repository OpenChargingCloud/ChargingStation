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

using System.Diagnostics.CodeAnalysis;

using Newtonsoft.Json.Linq;

using cloud.charging.open.ChargingStation.Configuration;

#endregion

namespace cloud.charging.open.ChargingStation
{

    /// <summary>
    /// The operator of this station as the web interface and the console read
    /// and change it: its name, the language of the display, and who it is in
    /// the roaming networks - its party id, and the country the station
    /// stands in.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Four fields of the "operator" section. Its logo and the e-mobility
    /// providers are not changed here: a logo is a file put up over SFTP, at
    /// "providers:edit" - see ChargingStation.Logos.cs -, or what the file says
    /// where there is none; the providers, their logos in the file and
    /// "offlineCards" are the configuration file's alone. They are shown, and
    /// kept as they are by every change made here.
    /// </para>
    /// <para>
    /// A change is taken at once. Whatever reads the operator - the display,
    /// the messages on it, the name over a session paid for at the screen, a
    /// charging ticket - reads it anew every time, and the section is one
    /// record that never changes, so a change replaces it whole and nothing
    /// reads half of one.
    /// </para>
    /// </remarks>
    public partial class ChargingStation
    {

        #region Data

        /// <summary>
        /// The fields of the "operator" section that are changed here, as the
        /// file writes them.
        /// </summary>
        public static readonly IReadOnlyList<String>  EditableOperatorFields  = [ "name", "language", "partyId", "country", "stationId" ];

        #endregion


        #region OperatorConfigurationJSON()

        /// <summary>
        /// Who runs this station, as the web interface reads it: GET
        /// /api/v1/configuration/operator - the four fields changed there,
        /// what is only shown, and whether the station starts a charge on a
        /// ticket by itself with what it says.
        /// </summary>
        public JObject OperatorConfigurationJSON()
        {

            var current  = Operator;
            var why      = WhyNoTickets;

            return new JObject(

                       new JProperty("name",          current.Name),
                       new JProperty("language",      current.Language),
                       new JProperty("partyId",       current.PartyId),
                       new JProperty("country",       current.Country),
                       new JProperty("stationId",     current.StationId),

                       // Shown, and changed elsewhere.
                       new JProperty("logo",          LogoJSON(LogosArea, OperatorLogoName, current.Logo)),
                       new JProperty("emps",          new JArray((current.EMPs ?? []).Select(provider => new JObject(
                                                          new JProperty("id",             provider.Id),
                                                          new JProperty("name",           provider.Name),
                                                          new JProperty("tokenPrefixes",  new JArray(provider.TokenPrefixes)),
                                                          new JProperty("logo",           LogoJSON(ProviderLogosArea, provider.Id, provider.Logo))
                                                      )))),
                       new JProperty("offlineCards",  current.OfflineCards ?? OperatorConfiguration.DenyOfflineCards),

                       new JProperty("tickets",       new JObject(
                                                          new JProperty("complete",  why is null),
                                                          new JProperty("why",       why)
                                                      )),

                       new JProperty("limits",        new JObject(
                                                          new JProperty("name",      EMobilityProvider.MaxNameLength),
                                                          new JProperty("language",  OperatorConfiguration.MaxLanguageLength),
                                                          new JProperty("stationId", OperatorConfiguration.MaxStationIdLength)
                                                      )),

                       new JProperty("file",          ConfigFile.Path)

                   );

        }

        #endregion

        #region TryUpdateOperator(JSON, out Error, out NotSaved)

        /// <summary>
        /// Change who runs this station: "name", "language", "partyId",
        /// "country" and "stationId" - those given, null or "" taking one away, the others
        /// left as they are. Held to what the configuration file is held to,
        /// written to it first, and taken at once.
        /// </summary>
        /// <remarks>
        /// Anything else is refused rather than passed over: a request that
        /// says something of the logo, the providers or "offlineCards" and is
        /// answered 200 would be believed to have changed it.
        /// </remarks>
        /// <param name="JSON">What changes, in the shape of the "operator" section.</param>
        /// <param name="Error">Why nothing was changed.</param>
        /// <param name="NotSaved">True where the configuration file could not be read or written: nothing about the change was wrong, and nothing was changed.</param>
        public Boolean TryUpdateOperator(JObject                           JSON,
                                         [NotNullWhen(false)] out String?  Error,
                                         out Boolean                       NotSaved)
        {

            Error     = null;
            NotSaved  = false;

            foreach (var property in JSON.Properties())
            {

                if (!EditableOperatorFields.Contains(property.Name))
                {
                    Error = NotChangedHere(property.Name);
                    return false;
                }

                if (property.Value.Type is not (JTokenType.String or JTokenType.Null))
                {
                    Error = $"'{OperatorConfiguration.SectionName}.{property.Name}' is text, or null to take it away.";
                    return false;
                }

                // One line, as the display shows it and the log says it.
                if (property.Value.Type == JTokenType.String && property.Value.Value<String>()!.Any(Char.IsControl))
                {
                    Error = $"'{OperatorConfiguration.SectionName}.{property.Name}' is one line of text, without control characters.";
                    return false;
                }

            }

            if (!JSON.HasValues)
                return true;

            OperatorConfiguration previous;
            OperatorConfiguration wanted;

            reconfigureLock.Wait();

            try
            {

                previous = Operator;

                // What the section says now, with what is given in place of it:
                // read as the file is read, so that a change is held to what a
                // station would be started with.
                var merged = previous.ToJSON();

                foreach (var property in JSON.Properties())
                    merged[property.Name] = property.Value.DeepClone();

                if (!OperatorConfiguration.TryParse(merged, out var parsed, out Error))
                    return false;

                wanted = parsed;

                if (JToken.DeepEquals(wanted.ToJSON(), previous.ToJSON()))
                    return true;

                // Everything this refuses is the file's: read, replaced, written.
                if (!ConfigFile.TryReplaceSection(OperatorConfiguration.SectionName, wanted.ToJSON(), out Error))
                {
                    NotSaved = true;
                    return false;
                }

                Operator = wanted;

            }
            finally
            {
                reconfigureLock.Release();
            }

            var identityChanged = previous.PartyId != wanted.PartyId || previous.Country != wanted.Country;

            Log.Notice($"Who runs this station changed: {ChangesOf(previous, wanted)}." +
                       (!identityChanged
                            ? ""
                            : WhyNoTickets is String why
                                  ? $" It starts no charge on a ticket by itself: {why}"
                                  : $" It starts a charge on a ticket by itself, as {CPO}{(Country is null ? "" : $" in {Country}")}."),
                       "operator", "config");

            return true;

        }

        #endregion

        #region (private static) NotChangedHere(Field) / ChangesOf(Before, After)

        /// <summary>
        /// Why the given field is not changed here, and where it is.
        /// </summary>
        private static String NotChangedHere(String Field)

            => Field switch {
                   "logo"          => $"'{OperatorConfiguration.SectionName}.logo' is not changed here: the operator's logo is a file put up over SFTP, in /{LogosArea}, or else what the configuration file says.",
                   "emps"          => $"'{OperatorConfiguration.SectionName}.emps' is not changed here: the e-mobility providers are the configuration file's to say.",
                   "offlineCards"  => $"'{OperatorConfiguration.SectionName}.offlineCards' is not changed here: whether a card starts a session while the back end cannot be asked is the configuration file's to say.",
                   _               => $"'{Field}' is nothing of the operator that is changed here: {String.Join(", ", EditableOperatorFields.Select(field => $"'{field}'"))} are."
               };

        /// <summary>
        /// What changed between the two, field by field, as the log says it.
        /// </summary>
        private static String ChangesOf(OperatorConfiguration  Before,
                                        OperatorConfiguration  After)
        {

            static String Said(String? Value)
                => Value is null ? "none" : $"\"{Value}\"";

            var changes = new List<String>();

            void Compare(String Field, String? Was, String? Is)
            {
                if (Was != Is)
                    changes.Add($"{Field} {Said(Is)} (was {Said(Was)})");
            }

            Compare("name",      Before.Name,      After.Name);
            Compare("language",  Before.Language,  After.Language);
            Compare("partyId",   Before.PartyId,   After.PartyId);
            Compare("country",   Before.Country,   After.Country);
            Compare("stationId", Before.StationId, After.StationId);

            return String.Join(", ", changes);

        }

        #endregion

        #region (private) LogoJSON(Area, Stem, Configured)

        /// <summary>
        /// A logo as the operator page shows it: the file put up over SFTP,
        /// where there is one, which wins - and else what the configuration
        /// file says, a URL or a picture held in it.
        /// </summary>
        /// <param name="Area">The area of the file: <see cref="LogosArea"/> or <see cref="ProviderLogosArea"/>.</param>
        /// <param name="Stem">Its name before the extension: "operator", or the id of a provider.</param>
        /// <param name="Configured">What the configuration file says of it.</param>
        private JObject LogoJSON(String   Area,
                                 String   Stem,
                                 String?  Configured)
        {

            var embedded = Configured?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true;

            return new JObject(
                       new JProperty("file",      LogoFileOf(Area, Stem)?.Name),
                       new JProperty("url",       embedded ? null : Configured),
                       new JProperty("embedded",  embedded)
                   );

        }

        #endregion

    }

}
