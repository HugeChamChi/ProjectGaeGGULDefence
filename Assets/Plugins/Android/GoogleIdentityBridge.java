package com.gaeggul.identity;

import android.app.Activity;
import android.os.CancellationSignal;
import androidx.annotation.Keep;
import androidx.credentials.CredentialManager;
import androidx.credentials.CredentialManagerCallback;
import androidx.credentials.GetCredentialRequest;
import androidx.credentials.GetCredentialResponse;
import androidx.credentials.exceptions.GetCredentialException;
import com.google.android.libraries.identity.googleid.GetGoogleIdOption;
import com.google.android.libraries.identity.googleid.GetSignInWithGoogleOption;
import com.google.android.libraries.identity.googleid.GoogleIdTokenCredential;
import java.util.concurrent.Executor;

/** Credential Manager bridge. Tokens stay in memory and are never logged or persisted. */
@Keep public final class GoogleIdentityBridge {
    @Keep
    public interface Callback {
        void onSuccess(String token);
        void onError(String reason);
    }
    @Keep public static final class Request {
        private final CancellationSignal cancellation = new CancellationSignal();
        public void cancel() { cancellation.cancel(); }
    }
    public static Request signIn(Activity activity, String clientId, String nonce, boolean interactive, Callback callback) {
        Request operation = new Request();
        activity.runOnUiThread(() -> {
            if (!interactive) {
                request(activity, operation, new GetGoogleIdOption.Builder().setServerClientId(clientId)
                    .setNonce(nonce).setFilterByAuthorizedAccounts(true).setAutoSelectEnabled(true).build(), callback);
                return;
            }
            // "Google로 로그인" 버튼 방식이 계정을 고른 뒤에도 취소로 끝나는 기기가 있어,
            // 실패하면 하단 계정 목록(GetGoogleIdOption, 전체 계정)으로 한 번 더 시도한다.
            request(activity, operation, new GetSignInWithGoogleOption.Builder(clientId).setNonce(nonce).build(), new Callback() {
                @Override public void onSuccess(String token) { callback.onSuccess(token); }
                @Override public void onError(String first) {
                    if (operation.cancellation.isCanceled()) { callback.onError(first); return; }
                    request(activity, operation, new GetGoogleIdOption.Builder().setServerClientId(clientId)
                        .setNonce(nonce).setFilterByAuthorizedAccounts(false).setAutoSelectEnabled(false).build(), new Callback() {
                            @Override public void onSuccess(String token) { callback.onSuccess(token); }
                            @Override public void onError(String second) { callback.onError(second + " (first: " + first + ")"); }
                        });
                }
            });
        });
        return operation;
    }

    private static void request(Activity activity, Request operation, androidx.credentials.CredentialOption option, Callback callback) {
        try {
            GetCredentialRequest request = new GetCredentialRequest.Builder().addCredentialOption(option).build();
            Executor executor = command -> activity.runOnUiThread(command);
            CredentialManager.create(activity).getCredentialAsync(activity, request, operation.cancellation, executor,
                new CredentialManagerCallback<GetCredentialResponse, GetCredentialException>() {
                    @Override public void onResult(GetCredentialResponse response) {
                        try {
                            GoogleIdTokenCredential credential = GoogleIdTokenCredential.createFrom(response.getCredential().getData());
                            callback.onSuccess(credential.getIdToken());
                        } catch (Exception error) { callback.onError("invalid_credential: " + error); }
                    }
                    @Override public void onError(GetCredentialException error) { callback.onError(error.getType() + ": " + error.getMessage()); }
                });
        } catch (Exception error) { callback.onError("credential_unavailable: " + error); }
    }
}
