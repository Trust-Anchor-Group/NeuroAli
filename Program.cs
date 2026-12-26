using NeuroAli;
using System.Text;
using Waher.Events;
using Waher.Events.Files;
using Waher.Events.Persistence;
using Waher.Mcp.Content;
using Waher.Mcp.Contract;
using Waher.Mcp.Events;
using Waher.Mcp.Files;
using Waher.Mcp.Identity;
using Waher.Mcp.Payments;
using Waher.Mcp.Script;
using Waher.Mcp.Xmpp;
using Waher.Networking;
using Waher.Networking.HTTP;
using Waher.Networking.HTTP.JsonRpc;
using Waher.Networking.HTTP.JsonRpc.Transports;
using Waher.Networking.HTTP.Mcp;
using Waher.Networking.Sniffers;
using Waher.Persistence;
using Waher.Persistence.Files;
using Waher.Runtime.Console;
using Waher.Runtime.Inventory;
using Waher.Runtime.Inventory.Loader;

internal class Program
{
	private static async Task Main(string[] Arguments)
	{
		try
		{
			// Parsing command-line parameters

			string WorkingFolder = Directory.GetCurrentDirectory();
			string ExecutableFolder = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location) ?? WorkingFolder;
			string s;
			int HttpPort = 8080;
			int i = 0;
			int c = Arguments.Length;

			while (i < 0)
			{
				s = Arguments[i++];

				switch (s)
				{
					case "-d":
						if (i < c)
						{
							WorkingFolder = Arguments[i++];
							if (!Directory.Exists(WorkingFolder))
								Directory.CreateDirectory(WorkingFolder);
						}
						else
							throw new Exception("Missing data folder.");
						break;

					case "-p":
						if (i < c)
						{
							s = Arguments[i++];
							if (!int.TryParse(s, out int Port) || Port <= ushort.MinValue || Port > ushort.MaxValue)
								throw new Exception("Invalid port number: " + s);

							HttpPort = Port;
						}
						else
							throw new Exception("Missing port number.");
						break;

					case "-h":
						Console.Out.WriteLine("Command-line parameters:");
						Console.Out.WriteLine();
						Console.Out.WriteLine("-d FOLDER     Sets the working folder where data is stored to FOLDER.");
						Console.Out.WriteLine("-p PORT       Defines the HTTP port number to use as PORT.");
						Console.Out.WriteLine("-h            Shows command-line parameters available.");
						return;
				}
			}

			// Initializing type inventory

			TypesLoader.Initialize();
			Types.SetModuleParameter("AppData", WorkingFolder);

			// Initializing database

			string DataFolder = Path.Combine(WorkingFolder, "Data");
			if (!Directory.Exists(DataFolder))
				Directory.CreateDirectory(DataFolder);

			Types.SetModuleParameter("Data", DataFolder);

			FilesProvider db = await FilesProvider.CreateAsync(DataFolder, "Default",
				8192, 10000, 8192, Encoding.UTF8, 10000, true, true);
			Database.Register(db);

			// Initializing event log

			string EventsFolder = Path.Combine(WorkingFolder, "Events");
			if (!Directory.Exists(EventsFolder))
				Directory.CreateDirectory(EventsFolder);

			Log.Register(new PersistedEventLog(90, new TimeSpan(05, 00, 00)));
			Log.Register(new XmlFileEventSink("Events",
				Path.Combine(EventsFolder, "Event Log %YEAR%-%MONTH%-%DAY%T%HOUR%.xml"),
				Path.Combine(ExecutableFolder, "Transforms", "EventXmlToHtml.xslt"), 7));

			// Initializing local web server

			string HttpLogFolder = Path.Combine(WorkingFolder, "HTTP");
			if (!Directory.Exists(HttpLogFolder))
				Directory.CreateDirectory(HttpLogFolder);

			HttpServer WebServer = new(HttpPort, new XmlFileSniffer(
				Path.Combine(HttpLogFolder, "HTTP %YEAR%-%MONTH%-%DAY%T%HOUR%.xml"),
				Path.Combine(ExecutableFolder, "Transforms", "SnifferXmlToHtml.xslt"),
				7, BinaryPresentationMethod.Hexadecimal));

			// Initializing MCP servers

			string McpLogFolder = Path.Combine(WorkingFolder, "MCP", "Sniffers");
			if (!Directory.Exists(McpLogFolder))
				Directory.CreateDirectory(McpLogFolder);
			
			string McpFilesFolder = Path.Combine(WorkingFolder, "MCP", "Files");
			if (!Directory.Exists(McpFilesFolder))
				Directory.CreateDirectory(McpFilesFolder);

			XmlFileSnifferSet McpSniffers = new(McpLogFolder,
				"MCP %YEAR%-%MONTH%-%DAY%T%HOUR%.xml", TimeSpan.FromHours(8),
				7, BinaryPresentationMethod.Hexadecimal);

			XmppMcpServer XmppMcpServer;
			FileStorageMcpServer FileStorageMcpServer;
			IdentityMcpServer IdentityMcpServer;

			WebServer.Register(new InternetContentMcpServer("/MCP/Content", McpSniffers));
			WebServer.Register(new EventLogMcpServer("/MCP/EventLog", McpSniffers));
			WebServer.Register(FileStorageMcpServer = new FileStorageMcpServer("/MCP/Files", McpFilesFolder, McpSniffers));
			WebServer.Register(XmppMcpServer = new XmppMcpServer("/MCP/XMPP", McpSniffers));
			WebServer.Register(IdentityMcpServer = new IdentityMcpServer("/MCP/Identity", XmppMcpServer, McpSniffers));
			WebServer.Register(new PaymentsMcpServer("/MCP/Payments", XmppMcpServer, IdentityMcpServer, McpSniffers));
			WebServer.Register(new ScriptMcpServer("/MCP/Script", McpSniffers));
			WebServer.Register(new ContractMcpServer("/MCP/Contract", FileStorageMcpServer, IdentityMcpServer, McpSniffers));

			StdioMcpServer Mcp = new (
				WebServer.GetRegisteredResources<HttpMcpServerResource>(),
				"/MCP", "StdioMcpServer", "Joined MCP Server", [], null, McpSniffers);

			WebServer.Register(Mcp);

			// STDIO JSON-RPC environment

			string JsonRpcFolder = Path.Combine(WorkingFolder, "JSON-RPC");
			if (!Directory.Exists(JsonRpcFolder))
				Directory.CreateDirectory(JsonRpcFolder);

			XmlFileSniffer JsonRpcSniffer = new(
				Path.Combine(JsonRpcFolder, "JSON-RPC %YEAR%-%MONTH%-%DAY%T%HOUR%.xml"),
				Path.Combine(ExecutableFolder, "Transforms", "SnifferXmlToHtml.xslt"),
				7, BinaryPresentationMethod.Hexadecimal);

			StdioUser StdioUser = new();
			string BaseUrl = "http://localhost:" + HttpPort.ToString() + "/MCP";
			CommunicationLayer StdioJsonRpcLayer = new(true, JsonRpcSniffer);

			static Task SendEvent(object _, NotificationEventArgs e)
			{
				string Event = JsonRpcWebService.FormatEventNotification(e);
				ConsoleOut.WriteLine(Event);
				return Task.CompletedTask;
			}

			// Starting modules

			await Types.StartAllModules(60000);

			// Main loop

			while (true)
			{
				string? Input = await ConsoleIn.ReadLineAsync();
				if (string.IsNullOrEmpty(Input))
					break;

				try
				{
					InternalJsonRpcCall JsonRpcCall = new(StdioJsonRpcLayer,
						StdioUser, BaseUrl, SendEvent, "STDIO");

					JsonRpcCall.SetSessionId("Internal");

					string Output = await Mcp.ExecuteJsonRpc(JsonRpcCall, Input, StdioJsonRpcLayer);

					if (!string.IsNullOrEmpty(Output))
						ConsoleOut.WriteLine(Output);
				}
				catch (Exception ex)
				{
					ConsoleError.WriteLine(ex.Message);
				}
			}
		}
		catch (Exception ex)
		{
			ConsoleError.WriteLine(ex.Message);
		}
		finally
		{
			await Types.StopAllModules();
		}
	}
}