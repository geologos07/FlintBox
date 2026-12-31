// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Threading.Channels;

namespace FlintBox;

internal sealed partial class DeviceOperations
{
    internal Task<string> RunAdminCommand(string? password, string command, bool allowed, CancellationToken token) =>
        Router.AdminConsole(Connection, password, command, allowed, token);

    internal Task RunAdminShell(string? password, ChannelReader<string> input, Action<string> display,
        bool allowed, CancellationToken token) =>
        Router.AdminInteractive(Connection, password, input, display, allowed, token);

    internal Task<AdminListing> ListFiles(string? password, string path, string? query, CancellationToken token) =>
        Router.AdminFiles(Connection, password, path, query, token);

    internal Task<IReadOnlyList<AdminFile>> ListMounts(string? password, CancellationToken token) =>
        Router.AdminMounts(Connection, password, token);

    internal Task DownloadFile(string? password, string remote, Stream output, long limit, CancellationToken token) =>
        Router.AdminDownload(Connection, password, remote, output, limit, token);

    internal Task UploadFile(string? password, Stream file, string destination, bool allowed, CancellationToken token) =>
        Router.AdminUpload(Connection, password, file, destination, allowed, token);

    internal Task<byte[]> CaptureSystemBackup(string? password, CancellationToken token) =>
        Router.AdminCapture(Connection, password, token);

    internal Task RestoreSystemBackup(string? password, AdminBackupContents backup,
        IReadOnlyList<AdminBackupEntry> selected, bool allowed, CancellationToken token) =>
        Router.AdminRestoreSelected(Connection, password, backup, selected, allowed, token);

    internal Task<AdminDevice> ReadAdminStatus(string? password, CancellationToken token) =>
        Router.AdminStatus(Connection, password, token);

    internal Task<(string Boot, IReadOnlyList<AdminFirmwareCheck> Checks)> ReadFirmwareReport(string? password,
        CancellationToken token) =>
        Router.AdminReadFirmwareReport(Connection, password, token);
}
