using System.Collections.Generic;
using PepperDash.Core;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;

namespace PepperDash.Essentials.Plugins.MockRoom
{
	/// <summary>
	/// Builds a <see cref="MockRoom"/> from a device of type <c>mockroom</c>. No properties: it is a bench sample.
	/// </summary>
	public class MockRoomFactory : EssentialsPluginDeviceFactory<MockRoom>
	{
		/// <summary>
		/// Sets the type name and the minimum Essentials version.
		/// </summary>
		public MockRoomFactory()
		{
			// Numeric only: Essentials parses it with System.Version, and a prerelease string skips loading the plugin.
			MinimumEssentialsFrameworkVersion = "3.0.0";

			TypeNames = new List<string> { "mockroom" };
		}

		/// <inheritdoc />
		public override EssentialsDevice BuildDevice(DeviceConfig dc)
		{
			Debug.LogDebug("[{key}] Factory creating a mock room from type {type}", dc.Key, dc.Type);
			return new MockRoom(dc.Key, dc.Name);
		}
	}
}
