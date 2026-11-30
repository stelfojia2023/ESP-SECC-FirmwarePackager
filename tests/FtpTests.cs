using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using SeccFirmwarePackager;

internal static class FtpTests
{
    internal sealed class Server : IDisposable
    {
        private readonly TcpListener listener;
        private readonly Thread thread;
        private readonly string expectedUser;
        private readonly string expectedPassword;
        private readonly int finalCode;
        public int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }
        public byte[] Uploaded;
        public string StoredPath;
        public byte[] DirectoryData;
        public string ListedPath;
        public bool SawWriteCommand;
        public Exception Error;

        public Server(string user, string password, int code)
        {
            expectedUser = user;
            expectedPassword = password;
            finalCode = code;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Start();
        }

        private void Run()
        {
            TcpListener passive = null;
            try
            {
                using (TcpClient control = listener.AcceptTcpClient())
                using (NetworkStream stream = control.GetStream())
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true))
                using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, true))
                {
                    control.ReceiveTimeout = 15000;
                    control.SendTimeout = 15000;
                    writer.NewLine = "\r\n";
                    writer.AutoFlush = true;
                    writer.WriteLine("220 Local FTP test fixture");
                    string current = "/";
                    bool correctUser = false;
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        int space = line.IndexOf(' ');
                        string command = (space < 0 ? line : line.Substring(0, space)).ToUpperInvariant();
                        string value = space < 0 ? "" : line.Substring(space + 1);
                        switch (command)
                        {
                            case "USER": correctUser = value == expectedUser; writer.WriteLine("331 Password required"); break;
                            case "PASS": writer.WriteLine(correctUser && value == expectedPassword ? "230 Logged in" : "530 Authentication failed"); break;
                            case "OPTS": writer.WriteLine("200 UTF8 enabled"); break;
                            case "FEAT": writer.WriteLine("211-Features\r\n UTF8\r\n211 End"); break;
                            case "SYST": writer.WriteLine("215 UNIX Type: L8"); break;
                            case "PWD": writer.WriteLine("257 \"/\" is current directory"); break;
                            case "CWD": current = value.StartsWith("/") ? value : current.TrimEnd('/') + "/" + value; writer.WriteLine("250 Directory changed"); break;
                            case "TYPE": writer.WriteLine("200 Type set"); break;
                            case "PASV":
                            case "EPSV":
                                if (passive != null) passive.Stop();
                                passive = new TcpListener(IPAddress.Loopback, 0);
                                passive.Start();
                                int p = ((IPEndPoint)passive.LocalEndpoint).Port;
                                writer.WriteLine(command == "EPSV" ? "229 Entering Extended Passive Mode (|||" + p + "|)" :
                                    "227 Entering Passive Mode (127,0,0,1," + (p / 256) + "," + (p % 256) + ")");
                                break;
                            case "STOR":
                                SawWriteCommand = true;
                                StoredPath = value.StartsWith("/") ? value : current.TrimEnd('/') + "/" + value;
                                if (finalCode == 550) { writer.WriteLine("550 Cannot store file"); break; }
                                if (passive == null) { writer.WriteLine("425 No data connection"); break; }
                                writer.WriteLine("150 Open data connection");
                                using (TcpClient data = passive.AcceptTcpClient())
                                using (NetworkStream incoming = data.GetStream())
                                using (MemoryStream received = new MemoryStream())
                                {
                                    incoming.CopyTo(received);
                                    Uploaded = received.ToArray();
                                }
                                passive.Stop(); passive = null;
                                writer.WriteLine(finalCode == 226 ? "226 Transfer complete" : (finalCode == 250 ? "250 Transfer complete" : "451 Transfer failed after data"));
                                break;
                            case "NLST":
                                ListedPath = value.Length == 0 ? current : (value.StartsWith("/") ? value : current.TrimEnd('/') + "/" + value);
                                if (finalCode == 550) { writer.WriteLine("550 Cannot list directory"); break; }
                                if (passive == null) { writer.WriteLine("425 No data connection"); break; }
                                writer.WriteLine("150 Open data connection");
                                using (TcpClient data = passive.AcceptTcpClient())
                                using (NetworkStream outgoing = data.GetStream())
                                {
                                    byte[] listing = DirectoryData ?? new byte[0];
                                    outgoing.Write(listing, 0, listing.Length);
                                }
                                passive.Stop(); passive = null;
                                writer.WriteLine(finalCode == 226 ? "226 Transfer complete" : (finalCode == 250 ? "250 Transfer complete" : "451 Transfer failed after data"));
                                break;
                            case "QUIT": writer.WriteLine("221 Goodbye"); return;
                            default: writer.WriteLine("200 OK"); break;
                        }
                    }
                }
            }
            catch (Exception e) { if (!(e is SocketException) && !(e is ObjectDisposedException) && !(e is IOException)) Error = e; }
            finally { if (passive != null) passive.Stop(); }
        }

        public void Dispose()
        {
            listener.Stop();
            thread.Join(2000);
        }
    }

    private static int checks;
    private static void Check(bool condition, string message)
    {
        checks++;
        if (!condition) throw new Exception(message);
    }

    private static void MustFail(Action action, string expected, string secret)
    {
        try { action(); }
        catch (InvalidDataException e)
        {
            Check(e.Message.IndexOf(expected, StringComparison.OrdinalIgnoreCase) >= 0, "Unexpected error classification");
            Check(String.IsNullOrEmpty(secret) || e.ToString().IndexOf(secret, StringComparison.Ordinal) < 0, "Credential leaked in error");
            return;
        }
        throw new Exception("Expected FTP operation to fail: " + expected);
    }

    private static void AddressTests()
    {
        FtpLocation location = FtpUploader.ParseAddress("ftp://test-user:pass.with.dot@127.0.0.1:2121/upgrade");
        Check(location.HasCredentials && location.Username == "test-user" && location.Password == "pass.with.dot", "Credentials not parsed");
        Check(location.DirectoryUri.Host == "127.0.0.1" && location.DirectoryUri.Port == 2121 && location.DirectoryUri.AbsolutePath == "/upgrade", "Host, port or path wrong");
        Check(location.DirectoryUri.UserInfo == "" && !location.DirectoryUri.AbsoluteUri.Contains("pass.with.dot"), "Address not sanitized");
        location = FtpUploader.ParseAddress("ftp://u%40example:p%40ss%3Aword@localhost/up%20grade");
        Check(location.Username == "u@example" && location.Password == "p@ss:word" && location.DirectoryUri.Port == 21, "Encoded credentials or default port wrong");
        Check(FtpUploader.FileUri(location, "firmware.bin").AbsoluteUri == "ftp://localhost/up%20grade/firmware.bin", "Destination path wrong");
        location = FtpUploader.ParseAddress("ftp://localhost:2121/upgrade/");
        Check(!location.HasCredentials, "Unexpected credential inference");
        MustFail(delegate { FtpUploader.ParseAddress("https://localhost/path"); }, "FTP 地址无效", null);
        MustFail(delegate { FtpUploader.ParseAddress("ftp://bad%0Auser:fake-secret@localhost/path"); }, "换行", "fake-secret");
        MustFail(delegate { FtpUploader.ParseAddress("ftp://localhost/path?query=1"); }, "查询参数", null);
        Console.WriteLine("PASS FTP address parsing, credential masking and encoded characters");
    }

    private static void DownloadAddressTests()
    {
        string problem;
        Uri target = new Uri("ftp://example.invalid:2121/Update/firmware.bin");
        string url = FtpUploader.OcppDownloadUrl(target, "test-user", "pass:word", out problem);
        Check(url == "ftp://test-user:pass:word@example.invalid:2121/Update/firmware.bin" && problem == null,
            "Download URL must preserve effective credentials, explicit port, path and filename");
        url = FtpUploader.OcppDownloadUrl(new Uri("ftp://example.invalid/file.bin"), "user", "", out problem);
        Check(url == "ftp://user:@example.invalid/file.bin" && problem == null, "Empty password and root directory");
        Check(FtpUploader.OcppDownloadUrl(new Uri("ftp://h/f"), new String('u', 47), "p", out problem) != null,
            "47-byte user is allowed");
        Check(FtpUploader.OcppDownloadUrl(new Uri("ftp://h/f"), "u", new String('p', 47), out problem) != null,
            "47-byte password is allowed");
        string[] badUsers = { "user@host", "user:name", "user%40host", new String('u', 48) };
        foreach (string user in badUsers)
            Check(FtpUploader.OcppDownloadUrl(target, user, "secret", out problem) == null &&
                  !String.IsNullOrEmpty(problem) && !problem.Contains("secret"), "Unrepresentable user must be reported safely");
        string[] badPasswords = { "p@ss", "p ss", "p%40ss", new String('p', 48) };
        foreach (string password in badPasswords)
            Check(FtpUploader.OcppDownloadUrl(target, "user", password, out problem) == null &&
                  !String.IsNullOrEmpty(problem) && !problem.Contains(password), "Unrepresentable password must be reported safely");
        foreach (string address in new[] { "ftp://example.invalid/up%20date/file.bin", "ftp://example.invalid/%E5%9B%BA%E4%BB%B6.bin", "ftp://[::1]/file.bin" })
            Check(FtpUploader.OcppDownloadUrl(new Uri(address), "user", "secret", out problem) == null && !String.IsNullOrEmpty(problem),
                "Unsupported encoded path or IPv6 target must not produce a device URL");
        string prefix = "ftp://u:p@h/";
        string maxFile = new String('a', 80);
        Check(FtpUploader.OcppDownloadUrl(new Uri("ftp://h/" + maxFile), "u", "p", out problem) == prefix + maxFile,
            "80-byte file name is allowed");
        Check(FtpUploader.OcppDownloadUrl(new Uri("ftp://h/" + maxFile + "x"), "u", "p", out problem) == null, "81-byte file name is refused");
        string baseAddress = "ftp://h/" + new String('d', 29) + "/" + maxFile;
        string boundary = FtpUploader.OcppDownloadUrl(new Uri(baseAddress), "u", "p", out problem);
        Check(boundary != null && boundary.Length == 122, "122-byte OCPP URL is allowed");
        Check(FtpUploader.OcppDownloadUrl(new Uri("ftp://h/" + new String('d', 30) + "/" + maxFile), "u", "p", out problem) == null,
            "123-byte OCPP URL is refused");
        Console.WriteLine("PASS OCPP FTP download address: credentials, remote path and device limits");
    }

    private static void UploadTests(string packagePath, string work, string legacyPath)
    {
        byte[] expected = File.ReadAllBytes(packagePath);
        using (Server server = new Server("test-user", "fake.with.dot", 226))
        {
            string address = "ftp://test-user:fake.with.dot@127.0.0.1:" + server.Port + "/upgrade";
            FtpUploadResult result = FtpUploader.Upload(packagePath, address, "", "");
            Check(result.StatusCode == 226 && result.Bytes == expected.Length, "Transfer did not complete");
            Check(result.OcppDownloadUrl == "ftp://test-user:fake.with.dot@127.0.0.1:" + server.Port + "/upgrade/" + Path.GetFileName(packagePath) && result.OcppDownloadProblem == null,
                "Successful upload must return a device address using the effective credentials");
            Check(result.RemoteUrl.IndexOf("test-user", StringComparison.Ordinal) < 0 && result.RemoteUrl.IndexOf("fake.with.dot", StringComparison.Ordinal) < 0, "Credentials in returned URL");
            Check(server.StoredPath == "/upgrade/" + Path.GetFileName(packagePath), "Remote file path mismatch: " + server.StoredPath);
            Check(server.Uploaded != null && Convert.ToBase64String(server.Uploaded) == Convert.ToBase64String(expected), "Uploaded bytes mismatch");
            Check(server.Error == null, "FTP fixture error");
        }
        string chinesePath = Path.Combine(work, "固件 包 测试.bin");
        File.WriteAllBytes(chinesePath, expected);
        using (Server server = new Server("u@example", "p@ss:word", 250))
        {
            string address = "ftp://u%40example:p%40ss%3Aword@127.0.0.1:" + server.Port + "/目录%20测试";
            FtpUploadResult result = FtpUploader.Upload(chinesePath, address, "", "");
            Check(result.StatusCode == 250 && result.Bytes == expected.Length, "250 final completion was not accepted");
            Check(result.OcppDownloadUrl == null && !String.IsNullOrEmpty(result.OcppDownloadProblem) && !result.OcppDownloadProblem.Contains("p@ss"),
                "Successful upload with unsupported address remains successful without a misleading device URL");
            Check(server.StoredPath == "/目录 测试/固件 包 测试.bin", "Unicode or space in remote path was not preserved: " + server.StoredPath);
            Check(server.Uploaded != null && Convert.ToBase64String(server.Uploaded) == Convert.ToBase64String(expected), "Unicode-path upload bytes mismatch");
        }
        string input = Path.Combine(work, "PFC-over-budget.bin");
        File.WriteAllBytes(input, new byte[250 * 1024 + 1]);
        string overPackage = Path.Combine(work, "over-budget-package.bin");
        PackageReport overReport = Packager.Build(new[] {
            new FirmwareInput { Type = FirmwareType.PFC, Path = input, Name = "PFC", Version = "V1" }
        }, overPackage);
        Check(overReport.Warnings.Count == 1, "Over-budget package must retain warning");
        byte[] overBytes = File.ReadAllBytes(overPackage);
        using (Server server = new Server("test-user", "fake-password", 226))
        {
            string address = "ftp://127.0.0.1:" + server.Port + "/upgrade";
            FtpUploadResult result = FtpUploader.Upload(overPackage, address, "test-user", "fake-password");
            Check(result.StatusCode == 226 && server.Uploaded != null &&
                  Convert.ToBase64String(server.Uploaded) == Convert.ToBase64String(overBytes),
                  "Over-budget package must pass upload validation and retain exact bytes");
        }
        using (Server server = new Server("test-user", "fake-password", 226))
        {
            string address = "ftp://127.0.0.1:" + server.Port + "/upgrade";
            MustFail(delegate { FtpUploader.Upload(legacyPath, address, "test-user", "fake-password"); }, "包标识", null);
            Check(!server.SawWriteCommand && server.Uploaded == null, "Legacy package must be rejected before transfer");
        }
        using (Server server = new Server("correct", "fake-password", 226))
        {
            string address = "ftp://wrong:do-not-print@127.0.0.1:" + server.Port + "/upgrade";
            MustFail(delegate { FtpUploader.Upload(packagePath, address, "", ""); }, "认证失败", "do-not-print");
            Check(server.Uploaded == null, "Authentication failure must not upload data");
        }
        using (Server server = new Server("test-user", "fake-password", 550))
        {
            string address = "ftp://127.0.0.1:" + server.Port + "/upgrade";
            MustFail(delegate { FtpUploader.Upload(packagePath, address, "test-user", "fake-password"); }, "拒绝写入", "fake-password");
        }
        using (Server server = new Server("test-user", "fake-password", 451))
        {
            string address = "ftp://127.0.0.1:" + server.Port + "/upgrade";
            MustFail(delegate { FtpUploader.Upload(packagePath, address, "test-user", "fake-password"); }, "451", "fake-password");
            Check(server.Uploaded != null, "Fixture must receive data before rejecting final completion");
        }
        string corrupt = Path.Combine(work, "invalid-package.bin");
        File.WriteAllBytes(corrupt, new byte[] { 1, 2, 3 });
        MustFail(delegate { FtpUploader.Upload(corrupt, "ftp://127.0.0.1/upgrade", "test", "fake"); }, "截断", "fake");
        Console.WriteLine("PASS loopback FTP: new and over-budget packages, legacy rejection, byte match and failure paths");
    }

    private static void OrdinaryFileTests(string work)
    {
        string textPath = Path.Combine(work, "普通 文件.txt");
        byte[] text = Encoding.UTF8.GetBytes("ordinary text; not a SECC package\r\n");
        File.WriteAllBytes(textPath, text);
        string emptyPath = Path.Combine(work, "empty.data");
        File.WriteAllBytes(emptyPath, new byte[0]);
        string largePath = Path.Combine(work, "large-image.dat");
        byte[] large = new byte[Packager.MaxPackageSize + 731];
        for (int i = 0; i < large.Length; i++) large[i] = (byte)(i * 31);
        File.WriteAllBytes(largePath, large);
        string[] paths = { textPath, emptyPath, largePath };
        byte[][] contents = { text, new byte[0], large };
        for (int i = 0; i < paths.Length; i++)
        {
            int final = i == 1 ? 250 : 226;
            using (Server server = new Server("plain-user", "plain-secret", final))
            {
                string address = "ftp://plain-user:plain-secret@127.0.0.1:" + server.Port + "/files";
                FtpUploadResult result = FtpUploader.UploadFile(paths[i], address, "", "");
                Check(result.StatusCode == final && result.Bytes == contents[i].LongLength, "Ordinary file count or completion mismatch");
                Check(server.Uploaded != null && Convert.ToBase64String(server.Uploaded) == Convert.ToBase64String(contents[i]), "Ordinary file bytes mismatch");
                Check(server.StoredPath == "/files/" + Path.GetFileName(paths[i]), "Ordinary remote file path mismatch");
                Check(!result.RemoteUrl.Contains("plain-secret") && !result.RemoteUrl.Contains("plain-user"), "Ordinary result exposes credentials");
                if (i == 0) Check(result.OcppDownloadUrl == null && !String.IsNullOrEmpty(result.OcppDownloadProblem), "Unicode file upload remains successful without an unsupported device address");
                else Check(result.OcppDownloadUrl == "ftp://plain-user:plain-secret@127.0.0.1:" + server.Port + "/files/" + Path.GetFileName(paths[i]), "Ordinary file generates a usable address after 226 or 250");
                Check(server.Error == null, "Ordinary FTP fixture error");
            }
        }
        // The existing package-only entry point must not become a generic upload path.
        MustFail(delegate { FtpUploader.Upload(largePath, "ftp://127.0.0.1/files", "plain-user", "plain-secret"); }, "6 MiB", "plain-secret");
        MustFail(delegate { FtpUploader.Upload(textPath, "ftp://127.0.0.1/files", "plain-user", "plain-secret"); }, "截断", "plain-secret");
        using (Server server = new Server("plain-user", "plain-secret", 550))
        {
            string address = "ftp://127.0.0.1:" + server.Port + "/files";
            MustFail(delegate { FtpUploader.UploadFile(textPath, address, "plain-user", "plain-secret"); }, "拒绝写入", "plain-secret");
            Check(server.Uploaded == null, "Refused ordinary upload must not transfer bytes");
        }
        using (Server server = new Server("plain-user", "plain-secret", 451))
        {
            string address = "ftp://127.0.0.1:" + server.Port + "/files";
            MustFail(delegate { FtpUploader.UploadFile(textPath, address, "plain-user", "plain-secret"); }, "451", "plain-secret");
            Check(server.Uploaded != null && server.Uploaded.Length == text.Length, "Final ordinary failure must follow data transfer");
        }
        using (Server server = new Server("plain-user", "plain-secret", 226))
        {
            string address = "ftp://wrong:private-value@127.0.0.1:" + server.Port + "/files";
            MustFail(delegate { FtpUploader.UploadFile(textPath, address, "", ""); }, "认证失败", "private-value");
            Check(server.Uploaded == null, "Ordinary authentication failure must not upload");
        }
        MustFail(delegate { FtpUploader.UploadFile(Path.Combine(work, "missing-private-value.txt"), "ftp://127.0.0.1/files", "u", "private-value"); }, "不可读取", "private-value");
        using (FileStream locked = new FileStream(textPath, FileMode.Open, FileAccess.Write, FileShare.None))
            MustFail(delegate { FtpUploader.UploadFile(textPath, "ftp://127.0.0.1/files", "u", "private-value"); }, "不可读取", "private-value");
        Console.WriteLine("PASS ordinary FTP files: non-BIN, empty, >6 MiB, exact bytes, 226/250, 530/550/451, unreadable and package-path isolation");
    }

    private static void DirectoryTests()
    {
        using (Server server = new Server("list-user", "list-secret", 226))
        {
            server.DirectoryData = Encoding.UTF8.GetBytes("PFC_TEST_V001.bin\r\n固件 空格.bin\r\n/upgrade/subdir\r\n");
            string address = "ftp://list-user:list-secret@127.0.0.1:" + server.Port + "/upgrade";
            FtpDirectoryResult result = FtpUploader.ListDirectory(address, "", "");
            Check(result.Entries.Length == 3 && result.Entries[0] == "PFC_TEST_V001.bin" &&
                result.Entries[1] == "固件 空格.bin" && result.Entries[2] == "/upgrade/subdir", "Directory names mismatch");
            Check(result.EncodingName == "UTF-8" && !result.DirectoryUrl.Contains("list-user") &&
                !result.DirectoryUrl.Contains("list-secret") && !result.DirectoryUrl.Contains("@"), "Listing exposed credentials or wrong encoding");
            Check(server.ListedPath.TrimEnd('/') == "/upgrade" && !server.SawWriteCommand && server.Uploaded == null, "Listing changed server or wrong directory");
        }
        using (Server server = new Server("list-user", "list-secret", 250))
        {
            FtpDirectoryResult result = FtpUploader.ListDirectory("ftp://127.0.0.1:" + server.Port + "/empty/", "list-user", "list-secret");
            Check(result.Entries.Length == 0 && !server.SawWriteCommand, "Empty directory was not returned safely");
        }
        using (Server server = new Server("list-user", "list-secret", 226))
        {
            server.DirectoryData = Encoding.GetEncoding(936).GetBytes("固件 版本.bin\r\n");
            FtpDirectoryResult result = FtpUploader.ListDirectory("ftp://127.0.0.1:" + server.Port + "/files", "list-user", "list-secret");
            Check(result.Entries.Length == 1 && result.Entries[0] == "固件 版本.bin" && result.EncodingName == "GBK", "GBK listing was not decoded");
        }
        using (Server server = new Server("correct", "list-secret", 226))
        {
            string address = "ftp://wrong:private-value@127.0.0.1:" + server.Port + "/upgrade";
            MustFail(delegate { FtpUploader.ListDirectory(address, "", ""); }, "认证失败", "private-value");
            Check(!server.SawWriteCommand && server.ListedPath == null, "Authentication failure must not list or upload");
        }
        using (Server server = new Server("list-user", "list-secret", 550))
        {
            MustFail(delegate { FtpUploader.ListDirectory("ftp://127.0.0.1:" + server.Port + "/missing", "list-user", "list-secret"); }, "拒绝读取", "list-secret");
            Check(!server.SawWriteCommand, "Refused listing must not upload");
        }
        using (Server server = new Server("list-user", "list-secret", 451))
        {
            server.DirectoryData = Encoding.UTF8.GetBytes("partial.bin\r\n");
            MustFail(delegate { FtpUploader.ListDirectory("ftp://127.0.0.1:" + server.Port + "/files", "list-user", "list-secret"); }, "失败", "list-secret");
            Check(!server.SawWriteCommand, "Failed listing must not upload");
        }
        using (Server server = new Server("list-user", "list-secret", 226))
        {
            StringBuilder many = new StringBuilder();
            for (int i = 0; i < 10001; i++) many.Append("item").Append(i).Append("\r\n");
            server.DirectoryData = Encoding.UTF8.GetBytes(many.ToString());
            MustFail(delegate { FtpUploader.ListDirectory("ftp://127.0.0.1:" + server.Port + "/files", "list-user", "list-secret"); }, "10,000", "list-secret");
        }
        using (Server server = new Server("list-user", "list-secret", 226))
        {
            server.DirectoryData = new byte[4 * 1024 * 1024 + 1];
            MustFail(delegate { FtpUploader.ListDirectory("ftp://127.0.0.1:" + server.Port + "/files", "list-user", "list-secret"); }, "4 MiB", "list-secret");
        }
        Console.WriteLine("PASS read-only FTP listing: UTF-8 and GBK names, empty, credentials, 530/550/451, complete-list limits");
    }

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 3) throw new Exception("Usage: FtpTests.exe <V2 sample> <fresh directory> <legacy package>");
            string work = Path.GetFullPath(args[1]);
            if (Directory.Exists(work)) throw new Exception("Test directory already exists.");
            Directory.CreateDirectory(work);
            AddressTests();
            DownloadAddressTests();
            UploadTests(Path.GetFullPath(args[0]), work, Path.GetFullPath(args[2]));
            OrdinaryFileTests(work);
            DirectoryTests();
            Console.WriteLine("PASS FTP assertions=" + checks);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine("FAIL FTP " + e.Message); return 1; }
    }
}

