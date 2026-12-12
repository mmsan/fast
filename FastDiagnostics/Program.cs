using System;
using System.Windows.Forms;

namespace FastDiagnostics
{
    internal static class Program
    {
        /// <summary>Prepares only authenticated offline bytes before starting the ordinary medium-integrity Host.</summary>
        [STAThread]
        private static int Main(string[] args)
        {
            bool prepareOnly = false;
            bool automaticSearch = false;
            string packageRoot = null;
            string cacheRoot = null;
            string searchLocale = null;
            string testConfig = null;
            string testRootMode = null;
            bool publisherTestPrepare = false;
            using (var runtime = new DiagnosticRuntime())
            {
                try
                {
                    for (int index = 0; index < args.Length; index++)
                    {
                        if (args[index] == "--prepare-only" && !prepareOnly) prepareOnly = true;
                        else if (args[index] == "--automatic-search" && !automaticSearch) automaticSearch = true;
                        else if (args[index] == "--search-locale" && searchLocale == null && index + 1 < args.Length)
                        {
                            searchLocale = args[++index];
                            if (!DiagnosticRuntime.IsCanonicalSearchLocale(searchLocale)) throw new DiagnosticFailure("DIAG_ARGUMENTS");
                        }
                        else if (args[index] == "--publisher-test-prepare" && !publisherTestPrepare) publisherTestPrepare = true;
                        else if (args[index] == "--test-root-mode" && testRootMode == null && index + 1 < args.Length)
                        {
                            testRootMode = args[++index];
                            if (testRootMode != "publisher") throw new DiagnosticFailure("DIAG_ARGUMENTS");
                        }
                        else if (args[index] == "--test-config" && testConfig == null && index + 1 < args.Length)
                            testConfig = args[++index];
                        else if (args[index] == "--package-root" && packageRoot == null && index + 1 < args.Length)
                            packageRoot = args[++index];
                        else if (args[index] == "--cache-root" && cacheRoot == null && index + 1 < args.Length)
                            cacheRoot = args[++index];
                        else throw new DiagnosticFailure("DIAG_ARGUMENTS");
                    }
                    if (testConfig != null && (!automaticSearch || prepareOnly || searchLocale != null)) throw new DiagnosticFailure("DIAG_ARGUMENTS");
                    if (prepareOnly && automaticSearch) throw new DiagnosticFailure("DIAG_ARGUMENTS");
                    if (searchLocale != null && (!automaticSearch || prepareOnly)) throw new DiagnosticFailure("DIAG_ARGUMENTS");
                    return runtime.Run(packageRoot, prepareOnly, automaticSearch, cacheRoot, searchLocale, testConfig, testRootMode, publisherTestPrepare);
                }
                catch (Exception error)
                {
                    string code = error is DiagnosticFailure ? ((DiagnosticFailure)error).Code : runtime.FailureCode;
                    runtime.RecordFailure(code, publisherTestPrepare || testRootMode != null);
                    if (!prepareOnly && !automaticSearch && !publisherTestPrepare && testRootMode == null && code != "DIAG_ARGUMENTS")
                        MessageBox.Show("诊断运行环境准备失败.\r\n错误代码: " + code +
                            "\r\n请将此代码和 diagnostic-prepare 日志提供给维护者.",
                            "FastGoTo Diagnostics", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
            }
        }
    }

    /// <summary>Exposes only fixed diagnostic identifiers, never source paths, credentials or exception stacks.</summary>
    internal sealed class DiagnosticFailure : Exception
    {
        internal string Code { get; private set; }

        /// <summary>Retains a publisher-defined bounded failure code.</summary>
        internal DiagnosticFailure(string code) : base(code)
        {
            Code = code;
        }
    }
}
