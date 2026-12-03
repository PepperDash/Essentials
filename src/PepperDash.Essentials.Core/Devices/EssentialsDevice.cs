using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PepperDash.Core;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using Serilog.Events;

namespace PepperDash.Essentials.Core;

/// <summary>
/// Defines the basic needs for an EssentialsDevice to enable it to be build by an IDeviceFactory class
/// </summary>
[Description("The base Essentials Device Class")]
public abstract class EssentialsDevice : Device
{

    /// <summary>
    /// Event that fires when the device has completed initialization. This is useful for any setup that needs to occur after all devices have been activated.
    /// </summary>
    public event EventHandler Initialized;

    private bool _isInitialized;

    /// <summary>
    /// Indicates whether the device has completed initialization. Initialization occurs after all devices have been activated, and is triggered by the DeviceManager.AllDevicesActivated event. This property can be used to determine when it is safe to perform actions that require all devices to be active.
    /// </summary>
    public bool IsInitialized
    {
        get { return _isInitialized; }
        private set
        {
            if (_isInitialized == value) return;

            _isInitialized = value;

            if (_isInitialized)
            {
                Initialized?.Invoke(this, new EventArgs());
            }
        }
    }

    /// <summary>
    /// Constructor
    /// </summary>
    /// <param name="key"></param>
    protected EssentialsDevice(string key)
        : base(key)
    {
        SubscribeToActivateComplete();
    }

    /// <summary>
    /// Constructor
    /// </summary>
    /// <param name="key"></param>
    /// <param name="name"></param>
    protected EssentialsDevice(string key, string name)
        : base(key, name)
    {
        SubscribeToActivateComplete();
    }

    private void SubscribeToActivateComplete()
    {
        DeviceManager.AllDevicesActivated += DeviceManagerOnAllDevicesActivated;
    }

    private void DeviceManagerOnAllDevicesActivated(object sender, EventArgs eventArgs)
    {
        Task.Run(() =>
        {
            try
            {
                Initialize();

                IsInitialized = true;
            }
            catch (Exception ex)
            {
                Debug.LogMessage(LogEventLevel.Error, this, "Exception initializing device: {0}", ex.Message);
                Debug.LogMessage(LogEventLevel.Debug, this, "Stack Trace: {0}", ex.StackTrace);
            }
        });
    }

    /// <summary>
    /// Override this method to perform any initialization that requires all devices to be activated. 
    /// This method is called automatically after the DeviceManager.AllDevicesActivated event is fired, 
    /// and should not be called directly.
    /// If this is not called then no Mobile Control messengers or IoT features will be created.
    /// </summary>
    /// <returns></returns>
    protected override bool CustomActivate()
    {
        CreateMobileControlMessengers();

        CreateIotFeatures();

        return base.CustomActivate();
    }

    /// <summary>
    /// Override this method to change which IoT features are created for this device during the Activation phase.
    /// With no IoT controller in the program nothing is created, and one information line says so if any device has
    /// IoT enabled in its config.
    /// </summary>
    protected virtual void CreateIotFeatures()
    {
        var controller = DeviceManager.AllDevices
            .OfType<IIotPushController>()
            .FirstOrDefault();

        if (controller == null)
        {
            IotDeviceSettings.NoteNoController(this);
            return;
        }

        controller.AddFeaturesForDevice(this);
    }

    /// <summary>
    /// Override this method to build and create custom Mobile Control Messengers during the Activation phase
    /// </summary>
    protected virtual void CreateMobileControlMessengers()
    {
        var controller = DeviceManager.AllDevices
            .OfType<IMobileControl>()
            .FirstOrDefault();

        if (controller == null)
        {
            Debug.LogMessage(
                LogEventLevel.Warning,
                this,
                "No IMobileControl controller found; default messengers will not be registered for {key}",
                Key);
            return;
        }

        controller.AddDefaultMessengersForDevice(this);
    }
}

/// <summary>
/// Provides a description for a device that can be used in the UI and other areas where a human-readable description of the device is needed.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = true)]
public class DescriptionAttribute : Attribute
{
    private string _Description;

    /// <summary>
    /// Constructor
    /// </summary>
    /// <param name="description"></param>
    public DescriptionAttribute(string description)
    {
        //Debug.LogMessage(LogEventLevel.Verbose, "Setting Description: {0}", description);
        _Description = description;
    }

    /// <summary>
    /// Gets the description of the device
    /// </summary>
    public string Description
    {
        get { return _Description; }
    }
}

/// <summary>
/// Provides a configuration snippet for a device that can be used in the UI and other areas where a sample configuration of the device is needed. This is especially useful for plugin developers to provide users with an example of how to configure their device.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = true)]
public class ConfigSnippetAttribute : Attribute
{
    private string _ConfigSnippet;

    /// <summary>
    /// Constructor
    /// </summary>
    /// <param name="configSnippet"></param>
    public ConfigSnippetAttribute(string configSnippet)
    {
        //Debug.LogMessage(LogEventLevel.Verbose, "Setting Config Snippet {0}", configSnippet);
        _ConfigSnippet = configSnippet;
    }

    /// <summary>
    /// Gets the configuration snippet for the device
    /// </summary>
    public string ConfigSnippet
    {
        get { return _ConfigSnippet; }
    }
}

/// <summary>
/// Provides a base class for creating device factories specifically designed for processor extension development in the Essentials framework. This class implements the IProcessorExtensionDeviceFactory interface and provides a structure for defining type names and building devices based on a DeviceConfig object.
/// </summary>
/// <typeparam name="T">The type of device that this factory creates. Must derive from <see cref="EssentialsDevice"/>.</typeparam>
public abstract class ProcessorExtensionDeviceFactory<T> : IProcessorExtensionDeviceFactory where T : EssentialsDevice
{
    #region IProcessorExtensionDeviceFactory Members

    /// <summary>
    /// A list of strings that can be used in the type property of a DeviceConfig object to build an instance of this device
    /// </summary>
    public List<string> TypeNames { get; protected set; }

    /// <summary>
    /// Loads an item to the ProcessorExtensionDeviceFactory.ProcessorExtensionFactoryMethods dictionary for each entry in the TypeNames list
    /// </summary>
    public void LoadFactories()
    {
        foreach (var typeName in TypeNames)
        {
            //Debug.LogMessage(LogEventLevel.Verbose, "Getting Description Attribute from class: '{0}'", typeof(T).FullName);
            var descriptionAttribute = typeof(T).GetCustomAttributes(typeof(DescriptionAttribute), true) as DescriptionAttribute[];
            string description = descriptionAttribute[0].Description;
            var snippetAttribute = typeof(T).GetCustomAttributes(typeof(ConfigSnippetAttribute), true) as ConfigSnippetAttribute[];
            ProcessorExtensionDeviceFactory.AddFactoryForType(typeName.ToLower(), description, typeof(T), BuildDevice);
        }
    }

    /// <summary>
    /// The method that will build the device
    /// </summary>
    /// <param name="dc">The device config</param>
    /// <returns>An instance of the device</returns>
    public abstract EssentialsDevice BuildDevice(DeviceConfig dc);

    #endregion

}

/// <summary>
/// Devices the basic needs for a Device Factory
/// </summary>
public abstract class EssentialsPluginDeviceFactory<T> : EssentialsDeviceFactory<T>, IPluginDeviceFactory where T : EssentialsDevice
{
    /// <summary>
    /// Specifies the minimum version of Essentials required for a plugin to run.  Must use the format Major.Minor.Build (ex. "1.4.33")
    /// </summary>
    public string MinimumEssentialsFrameworkVersion { get; protected set; }
}

/// <summary>
/// Provides a base class for creating device factories specifically designed for plugin development in the Essentials
/// framework.
/// </summary>
/// <remarks>This class is intended to be used by developers creating plugins for the Essentials framework. It
/// includes properties to specify the minimum required Essentials framework version and to track framework versions
/// used during development.</remarks>
/// <typeparam name="T">The type of device that this factory creates. Must derive from <see cref="EssentialsDevice"/>.</typeparam>
public abstract class EssentialsPluginDevelopmentDeviceFactory<T> : EssentialsDeviceFactory<T>, IPluginDevelopmentDeviceFactory where T : EssentialsDevice
{
    /// <summary>
    /// Specifies the minimum version of Essentials required for a plugin to run.  Must use the format Major.Minor.Build (ex. "1.4.33")
    /// </summary>
    public string MinimumEssentialsFrameworkVersion { get; protected set; }

    /// <summary>
    /// A list of Essentials framework versions that were used during the development of the plugin. This can be used to track which versions of the framework the plugin is compatible with, and can be helpful for users when determining whether a plugin will work with their current version of the Essentials framework.
    /// </summary>
    public List<string> DevelopmentEssentialsFrameworkVersions { get; protected set; }
}