using System;
using System.Collections.Generic;

namespace PepperDash.Essentials.Core.DeviceTypeInterfaces
{
    /// <summary>
    /// A store of per-person preferences: how somebody likes the panel itself to look and read,
    /// whichever room they are in.
    ///
    /// <para>The sibling of <see cref="IHasUserPresets"/>, and deliberately separate from it. A
    /// preset is a setup for a <em>kind</em> of room — what a triple routes means nothing in a
    /// single — so it is keyed by room type. A preference such as a dark theme or larger text is
    /// about the person and follows them everywhere, so it is keyed by the person alone. Folding
    /// the two into one bag would either scatter a preference across every room type or drag a
    /// room's setup into rooms it does not fit.</para>
    ///
    /// <para><b>There is no separate login.</b> A device that implements both interfaces answers
    /// <see cref="IHasUserPresets.UserLoggedIn"/> by raising
    /// <see cref="IHasUserPresets.UserPresetLoaded"/> and then <see cref="UserPreferencesLoaded"/>,
    /// and <see cref="IHasUserPresets.UserLoggedOut"/> forgets both. One sign-in is one lookup as far as the caller is concerned; a second login
    /// method would only invite the two to disagree about who is in the room.</para>
    ///
    /// <para><b>Values are strings, and absence is meaningful</b>, for the same reason as a
    /// preset: a key the caller does not name is a key it has no opinion about. A save is a merge
    /// onto what is stored, never a replacement, and implementers must read-modify-write.</para>
    ///
    /// <para>What the keys and values mean is the caller's business. The store keeps them as it
    /// was given them and hands them back unchanged, including any it does not recognise — a
    /// newer panel's preference must survive a round trip through an older store.</para>
    /// </summary>
    public interface IHasUserPreferences
    {
        /// <summary>
        /// Raised when the store has an answer about the current person's preferences — normally
        /// in response to <see cref="IHasUserPresets.UserLoggedIn"/>, but a store may push one at
        /// any time.
        ///
        /// <para>Always raised for a login, including when nothing is stored or the store could
        /// not be reached. <see cref="UserPreferencesLoadedEventArgs.IsStored"/> false with no
        /// values is a real answer — "this person has never chosen anything" — and a caller can act
        /// on it at once rather than waiting for one that is not coming.</para>
        /// </summary>
        event EventHandler<UserPreferencesLoadedEventArgs> UserPreferencesLoaded;

        /// <summary>
        /// Raised when a save finishes, successfully or not — including a save refused because
        /// nobody is logged in.
        /// </summary>
        event EventHandler<UserPreferencesSavedEventArgs> UserPreferencesSaved;

        /// <summary>
        /// Save these preferences against the person who is currently logged in, leaving every
        /// preference not named here as it is stored.
        ///
        /// <para><b>"Currently" means at the moment of the call.</b> Implementers settle who the
        /// save is for before returning and must not block the caller on the store's I/O; the
        /// outcome arrives as <see cref="UserPreferencesSaved"/>. That lets a caller flush a
        /// pending save and log the person out straight after, without the save finding nobody
        /// there when it finally runs.</para>
        /// </summary>
        /// <param name="values">
        /// The preferences to write. A key absent from this collection is not changed. A key
        /// present with a <b>null</b> value is removed from what is stored, which is how a person
        /// goes back to "no opinion" rather than to whatever value happened to be the default when
        /// they chose it.
        /// </param>
        void SaveUserPreferences(IDictionary<string, string> values);
    }

    /// <summary>
    /// The store's answer about the preferences of the person currently using the room.
    /// </summary>
    public class UserPreferencesLoadedEventArgs : EventArgs
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="UserPreferencesLoadedEventArgs"/> class.
        /// </summary>
        /// <param name="username">Who the answer is about, or null if nobody was found.</param>
        /// <param name="isStored">Whether that person has preferences saved.</param>
        /// <param name="values">Their preferences, exactly as they were saved.</param>
        public UserPreferencesLoadedEventArgs(string username, bool isStored,
            IReadOnlyDictionary<string, string> values)
        {
            Username = username;
            IsStored = isStored;
            Values = values ?? new Dictionary<string, string>();
        }

        /// <summary>Gets who the answer is about, or null if nobody was found.</summary>
        public string Username { get; }

        /// <summary>
        /// Gets a value indicating whether this person has preferences saved.
        ///
        /// <para>False when they have never saved any, and also when the store could not tell —
        /// a caller cannot distinguish the two and should not need to: either way there is
        /// nothing of theirs to apply.</para>
        /// </summary>
        public bool IsStored { get; }

        /// <summary>Gets their preferences, exactly as they were saved. Empty, never null.</summary>
        public IReadOnlyDictionary<string, string> Values { get; }
    }

    /// <summary>
    /// How a preferences save turned out.
    /// </summary>
    public class UserPreferencesSavedEventArgs : EventArgs
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="UserPreferencesSavedEventArgs"/> class.
        /// </summary>
        /// <param name="succeeded">Whether the store kept the preferences.</param>
        /// <param name="message">Why it did not, in terms a person can act on.</param>
        public UserPreferencesSavedEventArgs(bool succeeded, string message = null)
        {
            Succeeded = succeeded;
            Message = message;
        }

        /// <summary>Gets a value indicating whether the store kept the preferences.</summary>
        public bool Succeeded { get; }

        /// <summary>
        /// Gets why the save did not succeed, in terms a person can act on, or null when it did.
        /// </summary>
        public string Message { get; }
    }
}
