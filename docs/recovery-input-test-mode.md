# Recovery password input in test packages

The existing complete `../fast-core/package-test.bat` and incremental
`../fast-core/tests/host/test-package.bat` pipelines compile Host with
`FastRecoveryInputTest=true`. No additional command or runtime setting is required.
Only `RecoveryPasswordDialog` omits manual-input registration in that build.
Other protected windows and the global keyboard/mouse hook are unchanged.

Ordinary `build.ps1` defaults to false. Formal package/publish entrypoints fix the
property to false. There is no runtime switch in the formal application.
For build verification only, `build.ps1 -RecoveryInputTest` enables the same
compile property and suppresses both local deployment notifications.

Test assemblies carry `FastGoTo.RecoveryInputPolicy=TEST_AUTOMATED_INPUT`;
normal assemblies carry `MANUAL_INPUT_REQUIRED`. The new-feed boundary rejects
the test marker by default. The test pipeline explicitly requires the test marker
when composing its feed. Historical unmarked production inputs still require
the existing provenance gates. The policy inspection reads assembly bytes and
does not execute the candidate. Test mode participates in input recipes,
component and layout cache identities and independent reproduction.

The test Host can use ordinary product data. If it is pointed at real data,
automation can inject input into its recovery-password window: this is the
intentional security difference. Use the dedicated test machine and synthetic
data. This change does not authorize reading passwords/keys, changing Windows
security, disabling authentication, or automatically deploying a test build.

Repeatable bounded check: `tools/check-recovery-input-policy.ps1` compiles the
actual dialog preprocessor branch with a counting hook and real AssemblyInfo,
then checks both package-policy directions. It is not a real UI injection,
recovery, licensing or TPM test. Complete package and target acceptance remain
separate from compilation and this check.
