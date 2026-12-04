# Sign-in and subscription guidance

[中文](license-authorization.md) | English

This page explains user actions and status messages. Authorization protocols, ciphertext handling, internal state, protection design and service configuration belong to private technical documentation, not public sandbox verification materials.

## Sign in

- Use the application's sign-in entry and follow the supported account options it actually displays.
- Opening a browser or selecting an account provider does not confirm sign-in succeeded. Check the result displayed by the application after completion.
- Enter account information only on the corresponding service's official sign-in page. Do not paste passwords, verification codes or other credentials into issue reports, AI requests or public logs.

## View and refresh a subscription

- The tray's subscription entry shows the status and expiration information known to the application. A local display does not mean a fresh server query has just completed.
- Use the application's refresh action when an update is needed. If sign-in is required, use the official sign-in entry.
- Missing usable local sign-in state does not establish that the account has never subscribed. Do not infer account entitlements from absent local records.
- Follow the UI when networking is unavailable, sign-in needs recovery or refreshing fails. Do not delete databases, replace state files or downgrade versions to try to repair authorization.

## Free quota

- A search with results costs 1 use; a custom hotkey trigger or dynamic-script invocation each costs 0.2 uses. OCR and image matching share the existing rolling two-hour quota. Each costs 0.1 uses when a valid request is admitted. Requests for the same feature less than two seconds after its last charge are free and do not extend that window.
- At the quota limit, an already paid repeat window remains usable while authorization is valid, but a new window cannot start. Denial is an error, not an empty recognition result. Failure or cancellation after admission does not refund the charge.

## Purchase entry

If the application displays a purchase entry, opening its webpage only proceeds to the next step. It does not establish payment, renewal or updated entitlements. Check the product, price, renewal terms and conditions on the actual page. The webpage may require another sign-in with the corresponding account.

After a purchase, refresh status as instructed by the application. If the entry is unconfigured, disabled or marked unavailable, do not force it on by changing the application or internal configuration. Do not attach payment, account or authorization credentials to a public issue.

## Privacy and verification

Networking required for a user-initiated sign-in or subscription does not grant the closed Core arbitrary networking or authority to direct arbitrary open-side actions. Review actual open-side permission use with the [privacy and isolation guide](../PRIVACY.en.md).

To inspect Windows sandboxing, use the [user verification request](privacy-verification-request.en.md), [live-process inspection](privacy-ai-checks.md) and [test checklist](privacy-test-environments.md). These checks need no subscription technical design, real authorization credentials or internal test project.
