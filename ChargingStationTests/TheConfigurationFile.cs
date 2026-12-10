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

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.ChargingStation.Tests
{

    /// <summary>
    /// The configuration file of a station under test, read as a test reads it:
    /// while the station may be writing it.
    /// </summary>
    /// <remarks>
    /// The station writes the file into a temporary one and moves that over
    /// it. On Windows a reader that does not share the file for deletion -
    /// File.ReadAllText does not - collides with that move: the read fails
    /// with "being used by another process", or the station's write does. So
    /// it is opened sharing everything, and read again for a while where it
    /// is in the middle of being replaced all the same.
    /// </remarks>
    internal static class TheConfigurationFile
    {

        /// <summary>
        /// How long a file being replaced is waited for.
        /// </summary>
        private static readonly TimeSpan ReplacedWithin = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The configuration file in the given directory, as it stands.
        /// </summary>
        /// <param name="Directory">The directory of the station under test.</param>
        public static JObject In(String Directory)
            => Read(Path.Combine(Directory, "configuration.json"));

        /// <summary>
        /// A JSON file the station replaces as a whole, as it stands.
        /// </summary>
        /// <param name="File">The file.</param>
        public static JObject Read(String File)
        {

            var until = DateTime.UtcNow + ReplacedWithin;

            while (true)
            {
                try
                {

                    using var stream  = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader  = new StreamReader(stream);

                    return JObject.Parse(reader.ReadToEnd());

                }
                catch (Exception e) when ((e is IOException or JsonReaderException) && DateTime.UtcNow < until)
                {
                    Thread.Sleep(20);
                }
            }

        }

    }

}
