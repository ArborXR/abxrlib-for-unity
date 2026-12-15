using System;
using System.Collections;
using System.Collections.Generic;
using AbxrLib.Runtime.Core;
using AbxrLib.Runtime.Services.Auth;
using AbxrLib.Runtime.Services.Transport;
using AbxrLib.Runtime.Types;
using UnityEngine;

namespace AbxrLib.Runtime.Services.Data
{
    public class AbxrStorageService
    {
        private readonly AbxrAuthService _authService;
        private readonly Func<IAbxrTransport> _getTransport;
        private readonly Func<bool> _isRecording;

        internal AbxrStorageService(AbxrAuthService authService, MonoBehaviour runner, Func<IAbxrTransport> getTransport, Func<bool> isRecording = null)
        {
            _authService = authService ?? throw new ArgumentNullException(nameof(authService));
            _ = runner ?? throw new ArgumentNullException(nameof(runner));
            _getTransport = getTransport ?? throw new ArgumentNullException(nameof(getTransport));
            _isRecording = isRecording ?? (() => true);
        }

        // AbxrTransportRest manages its own send schedule via its internal tick coroutine.
        public void Start() { }
        public void Stop() { }

        public void ForceSend() => _getTransport()?.ForceSend();

        public void Add(string name, Dictionary<string, string> entry, Abxr.StorageScope scope, Abxr.StoragePolicy policy)
        {
            name ??= "";
            entry ??= new Dictionary<string, string>();
            var transport = _getTransport();
            var drop = DropReasonFor(transport, scope);
            if (drop != AbxrObserver.DropReason.None) transport = null;
            if (!AbxrObserver.IsObserved) { transport?.StorageAdd(name, entry, scope, policy); return; }
            long id = AbxrObserver.NextId();
            AbxrDataService.Report(id, AbxrObserver.RecordKind.Storage, name, null, entry,
                transport?.StorageAdd(name, entry, scope, policy, id),
                drop == AbxrObserver.DropReason.None ? AbxrObserver.DropReason.NotRecording : drop);
        }

        /// <summary>
        /// Why a write isn't kept, or None. Over REST, a write made while the session is signing in (device auth retrying
        /// offline, or a sign-in prompt open) is kept with the session, so an offline session uploads it when it's replayed.
        /// A user-scope one waits for the sign-in to name the user, and the transport drops it then if there's none. So does
        /// one written once signed in without a user while user data is syncing (SetUserData's sync, or the sync of user
        /// data set before sign-in). With no sign-in under way (after EndSession, before StartAuthentication, while the
        /// transport is being chosen) it's dropped: it would go to whoever signs in next. The service transport sends right
        /// away, so it needs a signed-in session.
        /// </summary>
        private AbxrObserver.DropReason DropReasonFor(IAbxrTransport transport, Abxr.StorageScope scope)
        {
            if (!_isRecording()) return AbxrObserver.DropReason.NotRecording;
            bool restTransport = transport != null && !transport.IsServiceTransport;
            if (!_authService.Authenticated)
                return restTransport && _authService.IsAuthenticationAttemptActive
                    ? AbxrObserver.DropReason.None
                    : AbxrObserver.DropReason.NotAuthenticated;
            if (scope != Abxr.StorageScope.User || AuthResponse.HasUser(_authService.ResponseData))
                return AbxrObserver.DropReason.None;
            return restTransport && _authService.UserMayStillBeNamed
                ? AbxrObserver.DropReason.None
                : AbxrObserver.DropReason.NoUser;
        }

        public IEnumerator Get(string name, Abxr.StorageScope scope, Action<List<Dictionary<string, string>>> callback)
        {
            if (!_authService.Authenticated) { callback?.Invoke(null); yield break; }
            var transport = _getTransport();
            if (transport == null) { callback?.Invoke(null); yield break; }
            yield return transport.StorageGetCoroutine(name ?? "", scope, callback);
        }

        public IEnumerator Delete(Abxr.StorageScope scope, string name = "")
        {
            if (!_authService.Authenticated) yield break;
            var transport = _getTransport();
            if (transport == null) yield break;
            yield return transport.StorageDeleteCoroutine(scope, name ?? "", _ => { });
        }
    }
}
