using System;
using System.IO;
using Siemens.Engineering;

namespace TiaOpennessMcp.Tia
{
    public partial class TiaManager
    {
        internal const string LayerRepairNote =
            "Items without a layer are not shown on the panel, and selecting one in the screen editor crashes TIA Portal. " +
            "Openness cannot read or set a layer, so the repair recreates the items; ask the user first. Per screen: " +
            "(1) back up the project (tia_archive_project); " +
            "(2) export the screen with hmi_export_json and run hmi_import_json on that export with dry_run=true; " +
            "(3) delete items with hmi_delete_screen_items: either the LayerlessItems names (they come back on top of the other items), " +
            "or every item name of the screen to keep the exported stacking order (this also puts items that had another layer on the default layer); " +
            "(4) import the export with hmi_import_json; if it fails, do not save: close without saving or retrieve the backup; " +
            "(5) check the recreated items (the export does not carry list properties such as polyline points or alarm and trend control columns), " +
            "save, and run this check again.";

        /// <summary>
        /// Reports WinCC Unified screen items without a layer by reading the saved project file (issue #23).
        /// Without a path the connected project's last saved state is read; nothing is changed or saved.
        /// </summary>
        public HmiLayerScanResult CheckHmiItemLayers(string? projectPath, string? screenName)
        {
            string? connectedPath = null;
            bool? unsaved = null;
            if (_project != null)
            {
                try
                {
                    connectedPath = _project.Path?.FullName;
                    unsaved = _project.IsModified;
                }
                catch (Exception error) when (error is EngineeringException || error is ObjectDisposedException || error is InvalidOperationException)
                {
                    // The project object is no longer usable (closed in TIA Portal); treat it as not open.
                }
            }

            if (string.IsNullOrWhiteSpace(projectPath))
            {
                if (connectedPath == null)
                {
                    throw new InvalidOperationException(_tiaPortal == null
                        ? "Pass project_path (the project's .apNN file or its directory), or attach to TIA Portal (tia_list_processes, then tia_connect) to check the open project."
                        : "Pass project_path (the project's .apNN file or its directory); the attached TIA Portal instance has no open project.");
                }
                projectPath = connectedPath;
            }

            HmiLayerScanResult result = HmiLayerScanner.Scan(projectPath!, screenName);
            bool sameProject = connectedPath != null && string.Equals(
                Path.GetDirectoryName(Path.GetFullPath(connectedPath)),
                Path.GetDirectoryName(Path.GetDirectoryName(result.PeDataFile)),
                StringComparison.OrdinalIgnoreCase);
            if (sameProject && unsaved == true)
                result.Warnings.Insert(0, "The open project has unsaved changes. This check reads the last saved state; save the project first to include them.");
            else if (sameProject && unsaved == null)
                result.Warnings.Insert(0, "Whether the open project has unsaved changes could not be read. This check reads the last saved state.");

            if (!result.Reliable)
            {
                result.Note = "This result is not reliable (see Warnings); do not repair items on its basis. " +
                    (result.LayerlessItemCount > 0 ? "Save the project and run the check again, or check the listed items in TIA Portal first." : "");
            }
            else if (result.ScreenCount == 0)
            {
                result.Note = "No WinCC Unified screens were found in this project.";
            }
            else if (result.LayerlessItemCount == 0)
            {
                result.Note = "No screen items without a layer were found.";
            }
            else
            {
                result.Note = LayerRepairNote;
            }
            result.Note = result.Note.Trim();
            return result;
        }
    }
}
