// Licensed to Finnovation Labs Limited under one or more agreements.
// Finnovation Labs Limited licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace FinnovationLabs.OpenBanking.Library.Connector.BankTests.BankTests;

/// <summary>
///     Fixtures shared by all test classes in this assembly. Created once per test run.
/// </summary>
[TestClass]
public static class AssemblyFixtures
{
    private static AppContextFixture? _appContextFixture;
    private static BankTestingFixture? _bankTestingFixture;

    /// <summary>
    ///     In-memory Open Banking Connector web app (used by tests to call the connector API).
    /// </summary>
    public static BankTestingFixture BankTestingFixture =>
        _bankTestingFixture ?? throw new InvalidOperationException("Shared fixtures not initialised.");

    /// <summary>
    ///     Testing host which listens on configured URLs (receives redirects from banks, etc).
    /// </summary>
    public static AppContextFixture AppContextFixture =>
        _appContextFixture ?? throw new InvalidOperationException("Shared fixtures not initialised.");

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext context)
    {
        Console.WriteLine("AssemblyFixtures AssemblyInitialize");

        // Only one manual test may be enabled at a time
        IReadOnlyList<string> enabledManualTests = ManualTests.EnabledTests;
        if (enabledManualTests.Count > 1)
        {
            throw new InvalidOperationException(
                "Only one manual test may be enabled at a time. Enabled: " +
                string.Join(", ", enabledManualTests));
        }

        _bankTestingFixture = new BankTestingFixture();
        _appContextFixture = new AppContextFixture();
    }

    [AssemblyCleanup]
    public static async Task AssemblyCleanup()
    {
        try
        {
            _appContextFixture?.Dispose();
        }
        finally
        {
            if (_bankTestingFixture is not null)
            {
                await _bankTestingFixture.DisposeAsync();
            }
        }
    }
}
