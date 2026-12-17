using System;
using System.Linq;
using Crestron.SimplSharp;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;

namespace PepperDash.Essentials.Plugins.MockRoom
{
	/// <summary>
	/// Bench mock of a room, for trying the Essentials IoT features without a touchpanel. It implements two interfaces
	/// the way a real room program would, and the console stands in for the panel:
	/// <list type="bullet">
	/// <item><see cref="IHasSessionFeedback"/>: <c>mockrate</c> raises a session rating, which the IoT <c>rating</c>
	/// feature sends as an event.</item>
	/// <item><see cref="IHasHelpRequests"/>: <c>mockhelp</c> asks for help, which the IoT <c>help</c> feature sends as an
	/// event; an answer sent to the processor as a <c>help.respond</c> command arrives on
	/// <see cref="HelpRequestChannel.ResponseReceived"/>, and <c>mockhelpshow</c> prints the latest one.</item>
	/// </list>
	/// </summary>
	/// <remarks>
	/// The room does not know about IoT, MQTT or shadows: it only implements the interfaces. That is the point of the
	/// example. A real program would show the answer on its panel instead of keeping it for the console.
	/// </remarks>
	public class MockRoom : EssentialsDevice, IHasSessionFeedback, IHasHelpRequests
	{
		private const string RateCommand = "mockrate";
		private const string HelpCommand = "mockhelp";
		private const string ShowCommand = "mockhelpshow";

		private static int _commandsAdded;

		/// <inheritdoc />
		public event EventHandler<SessionFeedbackEventArgs> SessionFeedbackReceived;

		/// <summary>
		/// The room's help requests and their answers. The IoT <c>help</c> feature subscribes to its
		/// <see cref="HelpRequestChannel.Requested"/> and calls its <see cref="HelpRequestChannel.ReceiveResponse"/>.
		/// </summary>
		public HelpRequestChannel HelpRequests { get; } = new HelpRequestChannel();

		/// <summary>
		/// The latest answer the room received, or null. Stands in for what a panel would be showing.
		/// </summary>
		public HelpResponseReceivedEventArgs LastHelpResponse { get; private set; }

		/// <summary>
		/// Creates the room and, for the first one, the console commands. Crestron refuses console help text over
		/// 79 bytes (ArgumentOutOfRangeException), so keep each one short.
		/// </summary>
		public MockRoom(string key, string name)
			: base(key, name)
		{
			// What a panel would do: listen for answers and show them. Here the answer is kept and logged.
			HelpRequests.ResponseReceived += (s, e) =>
			{
				LastHelpResponse = e;
				this.LogInformation("Mock room received a help answer from {from} for request {requestId}: {message}",
					e.From ?? "(unknown)", e.RequestId ?? "(none)", e.Message);
			};

			if (System.Threading.Interlocked.Exchange(ref _commandsAdded, 1) != 0) return;

			CrestronConsole.AddNewConsoleCommand(OnRate, RateCommand,
				"mockrate <roomKey> <up|down|none> [context] [user]: raise a rating",
				ConsoleAccessLevelEnum.AccessOperator);
			CrestronConsole.AddNewConsoleCommand(OnHelp, HelpCommand,
				"mockhelp <roomKey> [message]: ask for help",
				ConsoleAccessLevelEnum.AccessOperator);
			CrestronConsole.AddNewConsoleCommand(OnShow, ShowCommand,
				"mockhelpshow <roomKey>: show the latest help answer",
				ConsoleAccessLevelEnum.AccessOperator);
		}

		/// <summary>
		/// Raises one rating, as a room does when a panel reports it.
		/// </summary>
		/// <param name="rating">"up" or "good", "down" or "poor"; anything else is no answer.</param>
		/// <param name="context">What was rated. Blank means the session.</param>
		/// <param name="user">Who was signed in. Blank means nobody.</param>
		public SessionFeedbackEventArgs Rate(string rating, string context, string user)
		{
			var args = new SessionFeedbackEventArgs(ParseRating(rating), DateTime.Now, context, user);

			this.LogInformation("Mock rating on {context}: {rating} ({value}), user {user}",
				args.Context, args.Rating, (int)args.Rating, args.User ?? "(nobody signed in)");

			try
			{
				SessionFeedbackReceived?.Invoke(this, args);
			}
			catch (Exception e)
			{
				this.LogError(e, "Error raising SessionFeedbackReceived");
			}

			return args;
		}

		internal static eSessionRating ParseRating(string rating)
		{
			switch ((rating ?? string.Empty).Trim().ToLowerInvariant())
			{
				case "up":
				case "good":
					return eSessionRating.Up;
				case "down":
				case "poor":
					return eSessionRating.Down;
				default:
					return eSessionRating.None;
			}
		}

		private static MockRoom FindRoom(string key, string usage)
		{
			if (string.IsNullOrWhiteSpace(key))
			{
				CrestronConsole.ConsoleCommandResponse("Usage: {0}\r\nMock rooms: {1}\r\n", usage,
					string.Join(", ", DeviceManager.AllDevices.OfType<MockRoom>().Select(r => r.Key)));
				return null;
			}

			if (DeviceManager.GetDeviceForKey(key) is MockRoom room) return room;

			CrestronConsole.ConsoleCommandResponse("No mock room with key '{0}'\r\n", key);
			return null;
		}

		/// <summary>
		/// <c>mockrate &lt;roomKey&gt; &lt;up|down|none&gt; [context] [user name]</c>. The user name is the rest of the line.
		/// </summary>
		private static void OnRate(string line)
		{
			const string usage = "mockrate <roomKey> <up|down|none> [context] [user name]";
			var parts = (line ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
			var room = FindRoom(parts.Length >= 2 ? parts[0] : null, usage);
			if (room == null) return;

			var context = parts.Length > 2 ? parts[2] : null;
			var user = parts.Length > 3 ? string.Join(" ", parts.Skip(3)) : null;
			var args = room.Rate(parts[1], context, user);

			CrestronConsole.ConsoleCommandResponse("{0}: rating {1} ({2}) on {3}, user {4}\r\n",
				room.Key, (int)args.Rating, args.Rating, args.Context, args.User ?? "(nobody signed in)");
		}

		/// <summary>
		/// <c>mockhelp &lt;roomKey&gt; [message]</c>: what a panel's help button would call. The message is the rest of
		/// the line.
		/// </summary>
		private static void OnHelp(string line)
		{
			const string usage = "mockhelp <roomKey> [message]";
			var parts = (line ?? string.Empty).Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
			var room = FindRoom(parts.Length >= 1 ? parts[0] : null, usage);
			if (room == null) return;

			var request = room.HelpRequests.SendRequest(parts.Length > 1 ? parts[1] : null);

			CrestronConsole.ConsoleCommandResponse("{0}: help requested, requestId {1}\r\n", room.Key, request.RequestId);
		}

		/// <summary>
		/// <c>mockhelpshow &lt;roomKey&gt;</c>: what a panel would be showing.
		/// </summary>
		private static void OnShow(string line)
		{
			var room = FindRoom((line ?? string.Empty).Trim(), "mockhelpshow <roomKey>");
			if (room == null) return;

			var last = room.LastHelpResponse;
			if (last == null)
			{
				CrestronConsole.ConsoleCommandResponse("{0}: no help answer received yet\r\n", room.Key);
				return;
			}

			CrestronConsole.ConsoleCommandResponse("{0}: \"{1}\" from {2}, for request {3}, received {4:u}\r\n",
				room.Key, last.Message, last.From ?? "(unknown)", last.RequestId ?? "(none)", last.ReceivedAt);
		}
	}
}
