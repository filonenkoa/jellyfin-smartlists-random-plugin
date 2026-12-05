using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.SmartLists.Services.Playlists
{
    /// <summary>
    /// Sends play commands to a live Jellyfin session through <see cref="ISessionManager"/>.
    /// </summary>
    /// <remarks>
    /// Errors are deliberately not handled here: a missing session or a user without full play access
    /// surfaces as an exception that <see cref="ShuffleQueuePusher"/> logs while leaving its ledger untouched.
    /// The empty controlling session identifier skips Jellyfin's remote-control permission check, which
    /// is appropriate because the plugin acts on behalf of the server, not a remote client.
    /// </remarks>
    public sealed class SessionPlayCommandSender : IPlayCommandSender
    {
        private readonly ISessionManager _sessionManager;

        /// <summary>
        /// Initializes a new instance of the <see cref="SessionPlayCommandSender"/> class.
        /// </summary>
        /// <param name="sessionManager">The Jellyfin session manager.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="sessionManager"/> is null.</exception>
        public SessionPlayCommandSender(ISessionManager sessionManager)
        {
            _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        }

        /// <inheritdoc />
        public Task SendAsync(
            string sessionId,
            IReadOnlyList<Guid> itemIds,
            PlayCommand command,
            CancellationToken cancellationToken)
        {
            var request = new PlayRequest
            {
                ItemIds = itemIds.ToArray(),
                PlayCommand = command,
                ControllingUserId = Guid.Empty
            };

            return _sessionManager.SendPlayCommand(string.Empty, sessionId, request, cancellationToken);
        }
    }
}
