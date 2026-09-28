using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Client.Envir
{
    /// <summary>
    /// Guides shipped as data files: <c>Data\Guides\*.json</c>, listed in the Guides panel below the
    /// per-class item guides. Changing a guide means replacing its file - no client rebuild - and the
    /// client reads the folder once, on first use, so a new file shows after a restart.
    ///
    /// Schema 1 (written by MirBot's --export-guide for the Levelling Maps guide):
    /// { "schema": 1, "id", "title", "columns": [ { "header", "width" } ],
    ///   "sections": [ { "heading", "rows": [ { "type": "note", "text" } |
    ///                                        { "type": "row", "cells": [...], "colours": ["#RRGGBB" | null] } ] } ] }
    /// Widths are logical pixels; exactly one column has width 0 and takes the remaining space.
    ///
    /// A bad file never breaks the panel: every problem is logged with CEnvir.SaveError, naming the
    /// file, and that file is skipped.
    /// </summary>
    public static class DataGuideLoader
    {
        public const string Folder = @".\Data\Guides\";

        private const int MaxFiles = 32;
        private const long MaxFileBytes = 1024 * 1024;
        private const int MaxColumns = 6;
        private const int MaxColumnWidth = 400;
        private const int MaxRows = 5000;
        private const int MaxTextLength = 200;

        public static IReadOnlyList<GuideEntry> Load()
        {
            List<GuideEntry> guides = new List<GuideEntry>();

            string[] files;
            try
            {
                if (!Directory.Exists(Folder)) return guides;

                files = Directory.GetFiles(Folder, "*.json")
                    .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                    .Take(MaxFiles)
                    .ToArray();
            }
            catch (Exception ex)
            {
                CEnvir.SaveError($"Guides: could not list {Folder}: {ex.Message}");
                return guides;
            }

            HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string file in files)
            {
                try
                {
                    GuideEntry entry = LoadFile(file, ids, titles);
                    if (entry != null) guides.Add(entry);
                }
                catch (Exception ex)
                {
                    CEnvir.SaveError($"Guides: skipped {Path.GetFileName(file)}: {ex.Message}");
                }
            }

            return guides;
        }

        private static GuideEntry LoadFile(string file, HashSet<string> ids, HashSet<string> titles)
        {
            if (new FileInfo(file).Length > MaxFileBytes)
                throw new InvalidDataException($"larger than {MaxFileBytes / 1024} KB");

            JObject root;
            using (StreamReader text = File.OpenText(file))
            using (JsonTextReader reader = new JsonTextReader(text) { MaxDepth = 16, DateParseHandling = DateParseHandling.None })
                root = JObject.Load(reader);

            if (Int(root, "schema") != 1)
                throw new InvalidDataException($"unsupported schema {root["schema"]}");

            string id = Text(root, "id", true);
            string title = Text(root, "title", true);
            if (!ids.Add(id)) throw new InvalidDataException($"duplicate id '{id}'");
            if (!titles.Add(title)) throw new InvalidDataException($"duplicate title '{title}'");

            JArray columnArray = root["columns"] as JArray ?? throw new InvalidDataException("no columns");
            if (columnArray.Count < 1 || columnArray.Count > MaxColumns)
                throw new InvalidDataException($"{columnArray.Count} columns (1-{MaxColumns} allowed)");

            List<GuideColumn> columns = new List<GuideColumn>();
            foreach (JToken token in columnArray)
            {
                JObject column = token as JObject ?? throw new InvalidDataException("a column is not an object");
                int width = Int(column, "width");
                if (width < 0 || width > MaxColumnWidth)
                    throw new InvalidDataException($"column width {width} (0-{MaxColumnWidth} allowed)");
                columns.Add(new GuideColumn(Text(column, "header", false), width));
            }

            if (columns.Count(c => c.Width == 0) != 1)
                throw new InvalidDataException("exactly one column must have width 0");

            JArray sections = root["sections"] as JArray ?? throw new InvalidDataException("no sections");

            List<GuideRow> rows = new List<GuideRow>();
            foreach (JToken sectionToken in sections)
            {
                JObject section = sectionToken as JObject ?? throw new InvalidDataException("a section is not an object");
                rows.Add(GuideRow.Heading(Text(section, "heading", true)));

                JArray sectionRows = section["rows"] as JArray ?? new JArray();
                foreach (JToken rowToken in sectionRows)
                {
                    JObject row = rowToken as JObject ?? throw new InvalidDataException("a row is not an object");
                    string type = Text(row, "type", true);

                    if (type == "note")
                        rows.Add(GuideRow.Placeholder(Text(row, "text", false)));
                    else if (type == "row")
                        rows.Add(CellRow(row, columns.Count));
                    else
                        throw new InvalidDataException($"unknown row type '{type}'");

                    if (rows.Count > MaxRows) throw new InvalidDataException($"more than {MaxRows} rows");
                }
            }

            IReadOnlyList<GuideRow> built = rows.AsReadOnly();
            return new GuideEntry(title, string.Empty, () => built, columns.AsReadOnly());
        }

        private static GuideRow CellRow(JObject row, int columnCount)
        {
            JArray cells = row["cells"] as JArray ?? throw new InvalidDataException("a row has no cells");
            if (cells.Count != columnCount)
                throw new InvalidDataException($"a row has {cells.Count} cells for {columnCount} columns");

            List<string> texts = cells.Select(c => Limit(c.Type == JTokenType.Null ? string.Empty : (string)c)).ToList();

            List<Color?> colours = new List<Color?>();
            if (row["colours"] is JArray colourArray)
            {
                if (colourArray.Count > columnCount)
                    throw new InvalidDataException("more colours than cells");

                foreach (JToken colour in colourArray)
                    colours.Add(colour.Type == JTokenType.Null ? (Color?)null : ParseColour((string)colour));
            }

            return GuideRow.CellRow(texts.AsReadOnly(), colours.AsReadOnly());
        }

        /// <summary>Strictly "#RRGGBB".</summary>
        private static Color ParseColour(string value)
        {
            if (value == null || value.Length != 7 || value[0] != '#' ||
                !int.TryParse(value.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
                throw new InvalidDataException($"colour '{value}' is not #RRGGBB");

            return Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        }

        private static string Text(JObject owner, string name, bool required)
        {
            JToken token = owner[name];
            if (token == null || token.Type == JTokenType.Null)
            {
                if (required) throw new InvalidDataException($"missing '{name}'");
                return string.Empty;
            }

            if (token.Type != JTokenType.String) throw new InvalidDataException($"'{name}' is not text");

            string value = (string)token;
            if (required && string.IsNullOrWhiteSpace(value)) throw new InvalidDataException($"empty '{name}'");
            return Limit(value);
        }

        private static int Int(JObject owner, string name)
        {
            JToken token = owner[name];
            if (token == null || token.Type != JTokenType.Integer) throw new InvalidDataException($"'{name}' is not a whole number");
            return (int)token;
        }

        private static string Limit(string value) =>
            value == null ? string.Empty : value.Length <= MaxTextLength ? value : value.Substring(0, MaxTextLength);
    }
}
