using System;
using System.IO;
using System.Text.RegularExpressions;

namespace TiaOpennessMcp.Tools
{
    /// <summary>
    /// The input of tia_import_block and tia_import_plc_type: SIMATIC SD text (sd_code, optional sd_resources),
    /// SimaticML XML (xml_content), or a server-local .s7dcl or .xml file (file_path).
    /// Contains no Siemens types so the checks run (and can be tested) before TIA Portal is touched.
    /// </summary>
    public sealed class PlcImportDocument
    {
        public const string SimaticSdFormat = "simatic_sd";
        public const string XmlFormat = "xml";
        public const string CodeExtension = ".s7dcl";
        public const string ResourceExtension = ".s7res";

        /// <summary>"simatic_sd" or "xml".</summary>
        public string Format { get; private set; } = "";

        /// <summary>Inline .s7dcl text or SimaticML XML; null for a file.</summary>
        public string? Code { get; private set; }

        /// <summary>Inline .s7res text (SIMATIC SD only); null when not given.</summary>
        public string? Resources { get; private set; }

        /// <summary>Normalized full path when the input is a file; null for inline text.</summary>
        public string? FullPath { get; private set; }

        public bool IsSimaticSd => Format == SimaticSdFormat;

        public static PlcImportDocument Resolve(string? sdCode, string? sdResources, string? xmlContent, string? filePath)
        {
            if (string.IsNullOrWhiteSpace(sdCode)) sdCode = null;
            if (string.IsNullOrWhiteSpace(sdResources)) sdResources = null;
            if (string.IsNullOrWhiteSpace(xmlContent)) xmlContent = null;
            if (string.IsNullOrWhiteSpace(filePath)) filePath = null;

            int given = (sdCode != null ? 1 : 0) + (xmlContent != null ? 1 : 0) + (filePath != null ? 1 : 0);
            if (given != 1)
                throw new ArgumentException("Provide exactly one of sd_code, xml_content or file_path.");
            if (sdResources != null && sdCode == null)
                throw new ArgumentException(
                    "sd_resources needs sd_code. For a file_path import, put the .s7res file next to the .s7dcl file with the same name; it is imported with it.");

            if (sdCode != null)
            {
                if (LooksLikeXml(sdCode))
                    throw new ArgumentException("sd_code holds SimaticML XML; pass it as xml_content instead.");
                return new PlcImportDocument { Format = SimaticSdFormat, Code = sdCode, Resources = sdResources };
            }
            if (xmlContent != null)
            {
                if (!LooksLikeXml(xmlContent))
                    throw new ArgumentException("xml_content is not XML; pass SIMATIC SD text (.s7dcl) as sd_code instead.");
                return new PlcImportDocument { Format = XmlFormat, Code = xmlContent };
            }

            if (string.Equals(Path.GetExtension(filePath!.Trim()), ResourceExtension, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(
                    "file_path must be the .s7dcl file; the .s7res file with the same name in the same folder is imported with it.");

            PlcImportSourceResult file = PlcImportSource.Resolve(
                null, filePath, "sd_code", new[] { CodeExtension, ".xml" }, readText: false);
            bool sd = string.Equals(Path.GetExtension(file.FullPath), CodeExtension, StringComparison.OrdinalIgnoreCase);
            return new PlcImportDocument { Format = sd ? SimaticSdFormat : XmlFormat, FullPath = file.FullPath };
        }

        /// <summary>The .s7res file next to a .s7dcl file, or null when there is none.</summary>
        public static string? FindResourceFile(string codePath)
        {
            string candidate = Path.ChangeExtension(codePath, ResourceExtension);
            return File.Exists(candidate) ? candidate : null;
        }

        private static bool LooksLikeXml(string text) => text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith("<", StringComparison.Ordinal);

        private static readonly Regex DeclarationRegex = new Regex(
            "^[ \\t]*(ORGANIZATION_BLOCK|FUNCTION_BLOCK|FUNCTION|DATA_BLOCK|TYPE)[ \\t]+(?:\"([^\"]+)\"|([A-Za-z_][A-Za-z0-9_]*))",
            RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        // Block comments, so a declaration keyword at a line start inside (* ... *) or /* ... */ is not matched.
        private static readonly Regex BlockCommentRegex = new Regex(@"\(\*.*?\*\)|/\*.*?\*/", RegexOptions.Singleline | RegexOptions.CultureInvariant);

        /// <summary>
        /// The first block or type declaration of a SIMATIC SD (.s7dcl) text: kind (ORGANIZATION_BLOCK, FUNCTION_BLOCK,
        /// FUNCTION, DATA_BLOCK or TYPE) and name, or null when none is found. Pragmas in braces and comments before it are skipped.
        /// </summary>
        public static SimaticSdDeclaration? FindDeclaration(string? text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            Match match = DeclarationRegex.Match(BlockCommentRegex.Replace(text, " "));
            if (!match.Success) return null;
            string name = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
            return new SimaticSdDeclaration(match.Groups[1].Value.ToUpperInvariant(), name);
        }
    }

    public sealed class SimaticSdDeclaration
    {
        public SimaticSdDeclaration(string kind, string name)
        {
            Kind = kind;
            Name = name;
        }

        /// <summary>ORGANIZATION_BLOCK, FUNCTION_BLOCK, FUNCTION, DATA_BLOCK or TYPE.</summary>
        public string Kind { get; }

        public string Name { get; }

        public bool IsType => Kind == "TYPE";

        public bool IsOrganizationBlock => Kind == "ORGANIZATION_BLOCK";
    }
}
