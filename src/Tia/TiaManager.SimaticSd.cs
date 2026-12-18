using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Siemens.Engineering;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.Types;
using TiaOpennessMcp.Tools;

namespace TiaOpennessMcp.Tia
{
    // SIMATIC SD (Openness ExportAsDocuments / ImportFromDocuments): a block or PLC data type as a .s7dcl text file
    // (declaration and code) and an optional .s7res YAML file (multilingual texts, written only when the project has
    // several languages or the object has such texts). Supported for LAD, FBD and SCL blocks, DBs and PLC data types on
    // S7-1200/S7-1500; not for STL, GRAPH, know-how or write-protected blocks. An OB imported from SIMATIC SD is created
    // as a program cycle OB with a free number, so OB type and number do not survive a round trip.
    public partial class TiaManager
    {
        internal const string SimaticSdFormat = "simatic_sd";

        // Languages tia_get_block_code tries SIMATIC SD for in format 'auto' ("UDT" is a PLC data type).
        private static readonly string[] SimaticSdLanguages = { "LAD", "FBD", "SCL", "DB", "F_LAD", "F_FBD", "F_DB", PlcTypeCodeLanguage };

        internal static bool SimaticSdSupportsLanguage(string? programmingLanguage)
        {
            string language = (programmingLanguage ?? "").Trim().ToUpperInvariant();
            return SimaticSdLanguages.Contains(language);
        }

        // Why format 'auto' does not use SIMATIC SD for this object, or null when it does.
        internal static string? SimaticSdSkipReason(string? programmingLanguage, bool isKnowHowProtected)
        {
            if (isKnowHowProtected)
                return "know-how protected blocks cannot be exported in SIMATIC SD";
            if (!SimaticSdSupportsLanguage(programmingLanguage))
                return $"SIMATIC SD supports LAD, FBD and SCL blocks, DBs and PLC data types, not {programmingLanguage}";
            return null;
        }

        internal static string FormatDocumentMessages(IEnumerable<string> messages)
        {
            var list = messages.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).ToList();
            return list.Count == 0 ? "TIA Portal gave no details" : string.Join(" | ", list);
        }

        private static List<string> ReadDocumentMessages(DocumentResultMessageComposition? messages)
        {
            var list = new List<string>();
            if (messages == null) return list;
            foreach (DocumentResultMessage message in messages)
            {
                if (!string.IsNullOrWhiteSpace(message?.Message))
                    list.Add(message!.Message.Trim());
            }
            return list;
        }

        // Reads a text file by its BOM, UTF-8 otherwise, without a leading BOM character.
        private static string ReadDocumentText(string path) => File.ReadAllText(path, Encoding.UTF8).TrimStart('﻿');

        // Exports one block or PLC data type in SIMATIC SD into a fresh temporary folder and reads the files.
        // Returns null on success, or the reason the export failed (never throws for Openness errors).
        private static string? TryExportSimaticSd(
            Func<DirectoryInfo, string, DocumentExportResult> export,
            string targetName,
            out SimaticSdDocument? document)
        {
            document = null;
            string directory = Path.Combine(Path.GetTempPath(), $"tia_sd_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(directory);
                string baseName = SafeFileName(targetName);
                DocumentExportResult result = export(new DirectoryInfo(directory), baseName);
                List<string> messages = ReadDocumentMessages(result.Messages);

                string? codePath = Path.Combine(directory, baseName + PlcImportDocument.CodeExtension);
                if (!File.Exists(codePath))
                    codePath = Directory.GetFiles(directory, "*" + PlcImportDocument.CodeExtension).OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault();
                if (result.State == DocumentResultState.Failure || codePath == null)
                {
                    return $"SIMATIC SD export of '{targetName}' failed (state {result.State}): {FormatDocumentMessages(messages)}.";
                }

                string resourcePath = Path.ChangeExtension(codePath, PlcImportDocument.ResourceExtension);
                document = new SimaticSdDocument
                {
                    Code = ReadDocumentText(codePath),
                    Resources = File.Exists(resourcePath) ? ReadDocumentText(resourcePath) : null,
                    State = result.State.ToString(),
                    Messages = messages
                };
                return null;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                return $"SIMATIC SD export of '{targetName}' failed: {ex.Message}";
            }
            finally
            {
                try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // Exports one block or PLC data type in SIMATIC SD and copies the files (<baseName>.s7dcl, optional .s7res)
        // into targetDirectory, rewriting a file only when its bytes changed. Returns the written file names with
        // their changed flag. Throws InvalidOperationException when the export fails.
        // Throws InvalidOperationException when TIA Portal cannot export the object in SIMATIC SD (the caller falls back
        // to SimaticML) and IOException/UnauthorizedAccessException when a target file cannot be written.
        // partialWarning is set when TIA Portal reports PartialSuccess (the files may be incomplete).
        private static List<KeyValuePair<string, bool>> ExportSimaticSdFiles(
            Func<DirectoryInfo, string, DocumentExportResult> export,
            string targetName,
            string targetDirectory,
            string baseName,
            out string? partialWarning)
        {
            partialWarning = null;
            string directory = Path.Combine(Path.GetTempPath(), $"tia_sd_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(directory);
                DocumentExportResult result;
                try
                {
                    result = export(new DirectoryInfo(directory), baseName);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    throw new InvalidOperationException($"SIMATIC SD export failed: {ex.Message}", ex);
                }
                List<string> messages = ReadDocumentMessages(result.Messages);
                if (result.State == DocumentResultState.PartialSuccess)
                    partialWarning = $"TIA Portal reported a partial SIMATIC SD export: {FormatDocumentMessages(messages)}";
                string[] produced = Directory.GetFiles(directory)
                    .Where(p => p.EndsWith(PlcImportDocument.CodeExtension, StringComparison.OrdinalIgnoreCase) ||
                                p.EndsWith(PlcImportDocument.ResourceExtension, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => p, StringComparer.Ordinal)
                    .ToArray();
                if (result.State == DocumentResultState.Failure ||
                    !produced.Any(p => p.EndsWith(PlcImportDocument.CodeExtension, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException($"SIMATIC SD export failed (state {result.State}): {FormatDocumentMessages(messages)}.");
                }

                if (produced.GroupBy(p => Path.GetExtension(p).ToLowerInvariant()).Any(g => g.Count() > 1))
                {
                    throw new InvalidOperationException(
                        $"SIMATIC SD export wrote several files of one kind ({string.Join(", ", produced.Select(Path.GetFileName))}); expected one .s7dcl and at most one .s7res.");
                }

                Directory.CreateDirectory(targetDirectory);
                var written = new List<KeyValuePair<string, bool>>();
                foreach (string file in produced)
                {
                    string name = baseName + Path.GetExtension(file).ToLowerInvariant();
                    string target = Path.Combine(targetDirectory, name);
                    byte[] bytes = File.ReadAllBytes(file);
                    bool changed = !File.Exists(target) || !File.ReadAllBytes(target).SequenceEqual(bytes);
                    if (changed)
                        File.WriteAllBytes(target, bytes);
                    written.Add(new KeyValuePair<string, bool>(name, changed));
                }
                return written;
            }
            finally
            {
                try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // Writes the SIMATIC SD input into a fresh temporary folder (inline text as UTF-8 with BOM; a file and its
        // .s7res copied unchanged, so other files next to it never take part) and runs the import there.
        private static T ImportSimaticSdDocument<T>(
            PlcImportDocument document,
            Func<DirectoryInfo, string, T> import)
        {
            string directory = Path.Combine(Path.GetTempPath(), $"tia_sd_import_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(directory);
                string baseName;
                if (document.FullPath != null)
                {
                    baseName = Path.GetFileNameWithoutExtension(document.FullPath);
                    File.Copy(document.FullPath, Path.Combine(directory, baseName + PlcImportDocument.CodeExtension));
                    string? resource = PlcImportDocument.FindResourceFile(document.FullPath);
                    if (resource != null)
                        File.Copy(resource, Path.Combine(directory, baseName + PlcImportDocument.ResourceExtension));
                }
                else
                {
                    baseName = SafeFileName(PlcImportDocument.FindDeclaration(document.Code)?.Name ?? "import");
                    var utf8WithBom = new UTF8Encoding(true);
                    File.WriteAllText(Path.Combine(directory, baseName + PlcImportDocument.CodeExtension), document.Code ?? "", utf8WithBom);
                    if (document.Resources != null)
                        File.WriteAllText(Path.Combine(directory, baseName + PlcImportDocument.ResourceExtension), document.Resources, utf8WithBom);
                }
                return import(new DirectoryInfo(directory), baseName);
            }
            finally
            {
                try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // The .s7dcl text of the input (inline or read from the file) for the pre-import checks; null when unreadable.
        private static string? ReadSimaticSdCode(PlcImportDocument document)
        {
            if (document.Code != null) return document.Code;
            if (document.FullPath == null) return null;
            try { return PlcImportSource.ReadText(document.FullPath); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
        }

        private static ImportDocumentOptions DocumentImportOptions(bool overwrite) =>
            overwrite ? ImportDocumentOptions.Override : ImportDocumentOptions.None;

        // Rejects a PLC data type passed to tia_import_block; returns the declaration (null when none is found).
        private static SimaticSdDeclaration? CheckSimaticSdBlockDeclaration(PlcImportDocument document)
        {
            SimaticSdDeclaration? declaration = PlcImportDocument.FindDeclaration(ReadSimaticSdCode(document));
            if (declaration != null && declaration.IsType)
                throw new ArgumentException($"The SIMATIC SD text declares the PLC data type '{declaration.Name}'; import it with tia_import_plc_type.");
            return declaration;
        }

        // TIA Portal may skip an existing object without an error when Override is not set; report that instead of success.
        private static void ThrowIfNothingImported(int importedCount, bool overwrite, string kind, string fromFile, List<string> messages)
        {
            if (importedCount > 0)
                return;
            string details = messages.Count > 0 ? " TIA Portal messages: " + FormatDocumentMessages(messages) : "";
            throw new InvalidOperationException(overwrite
                ? $"TIA Portal reported no imported {kind} for the SIMATIC SD{fromFile}.{details}"
                : $"TIA Portal imported no {kind} from the SIMATIC SD{fromFile}; with overwrite=false an existing {kind} of that name is not replaced.{details}");
        }

        private string ImportBlockSimaticSd(PlcSoftware plc, PlcBlockGroup targetGroup, PlcImportDocument document, bool overwrite)
        {
            SimaticSdDeclaration? declaration = CheckSimaticSdBlockDeclaration(document);

            string fromFile = document.FullPath == null ? "" : $" from '{document.FullPath}'";
            DocumentImportResultForBlocks result = ImportSimaticSdDocument(document,
                (directory, baseName) => targetGroup.Blocks.ImportFromDocuments(directory, baseName, DocumentImportOptions(overwrite)));
            List<string> messages = ReadDocumentMessages(result.Messages);
            List<PlcBlock> imported = result.ImportedPlcBlocks?.ToList() ?? new List<PlcBlock>();

            if (result.State == DocumentResultState.Failure)
                throw new InvalidOperationException($"SIMATIC SD import{fromFile} failed: {FormatDocumentMessages(messages)}. Nothing was imported.");
            if (result.State == DocumentResultState.Success)
                ThrowIfNothingImported(imported.Count, overwrite, "block", fromFile, messages);

            var lines = new List<string>();
            string names = string.Join(", ", imported.Select(b => $"'{b.Name}' (Number {b.Number}, Language {b.ProgrammingLanguage})"));
            if (result.State == DocumentResultState.PartialSuccess)
                lines.Add($"Partially imported SIMATIC SD{fromFile}: {(names.Length > 0 ? names : "no block reported")}. Some content was not imported; see the TIA Portal messages.");
            else
                lines.Add(imported.Count > 0
                    ? $"Successfully imported block {names} from SIMATIC SD{fromFile}. Total imported: {imported.Count}."
                    : $"Successfully imported SIMATIC SD{fromFile}.");
            if (messages.Count > 0)
                lines.Add("TIA Portal messages: " + FormatDocumentMessages(messages));

            var warnings = new List<string>();
            foreach (OB ob in imported.OfType<OB>())
            {
                string? secondaryType = null;
                try { secondaryType = ob.SecondaryType; }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
                lines.Add($"OB '{ob.Name}' is OB{ob.Number} with SecondaryType '{secondaryType ?? "unknown"}'.");
            }
            if ((declaration != null && declaration.IsOrganizationBlock) || imported.OfType<OB>().Any())
            {
                warnings.Add("SIMATIC SD does not carry the OB type or number: TIA Portal creates an OB imported from SIMATIC SD as a program cycle OB with a free number. " +
                             "Check SecondaryType and number above; to keep another OB type (cyclic interrupt, startup, ...) import SimaticML instead (tia_get_block_code format 'xml').");
            }

            return AppendImportNotes(string.Join(Environment.NewLine, lines), DescribeImportedObAttributes(imported, GetObTimeUnit(plc)), warnings);
        }

        private static string ImportTypeSimaticSd(PlcSoftware plc, PlcImportDocument document, bool overwrite)
        {
            string? code = ReadSimaticSdCode(document);
            SimaticSdDeclaration? declaration = PlcImportDocument.FindDeclaration(code);
            if (declaration != null && !declaration.IsType)
                throw new ArgumentException($"The SIMATIC SD text declares a block ({declaration.Kind} '{declaration.Name}'), not a PLC data type; import it with tia_import_block.");

            string fromFile = document.FullPath == null ? "" : $" from '{document.FullPath}'";
            DocumentImportResultForTypes result = ImportSimaticSdDocument(document,
                (directory, baseName) => plc.TypeGroup.Types.ImportFromDocuments(directory, baseName, DocumentImportOptions(overwrite)));
            List<string> messages = ReadDocumentMessages(result.Messages);
            List<PlcType> imported = result.ImportedPlcTypes?.ToList() ?? new List<PlcType>();

            if (result.State == DocumentResultState.Failure)
                throw new InvalidOperationException($"SIMATIC SD import{fromFile} failed: {FormatDocumentMessages(messages)}. Nothing was imported.");
            if (result.State == DocumentResultState.Success)
                ThrowIfNothingImported(imported.Count, overwrite, "PLC data type", fromFile, messages);

            string names = string.Join(", ", imported.Select(t => $"'{t.Name}'"));
            string text = result.State == DocumentResultState.PartialSuccess
                ? $"Partially imported SIMATIC SD{fromFile}: {(names.Length > 0 ? names : "no PLC data type reported")}. Some content was not imported; see the TIA Portal messages."
                : imported.Count > 0
                    ? $"Successfully imported PLC Type {names} from SIMATIC SD{fromFile}. Total imported: {imported.Count}."
                    : $"Successfully imported SIMATIC SD{fromFile}.";
            if (messages.Count > 0)
                text += Environment.NewLine + "TIA Portal messages: " + FormatDocumentMessages(messages);
            return text;
        }
    }

    internal sealed class SimaticSdDocument
    {
        public string Code { get; set; } = "";
        public string? Resources { get; set; }
        public string State { get; set; } = "";
        public List<string> Messages { get; set; } = new List<string>();
    }
}
