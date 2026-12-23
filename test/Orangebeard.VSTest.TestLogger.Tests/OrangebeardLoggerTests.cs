using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Client;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Orangebeard.Client.V3.Entity;
using Orangebeard.Client.V3.Entity.Log;
using Orangebeard.Client.V3.Entity.Test;
using TestResult = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestResult;

namespace Orangebeard.VSTest.TestLogger.Tests
{
    [TestClass]
    public class OrangebeardLoggerTests
    {
        /// <summary>Raises the events that vstest raises during a test run.</summary>
        private sealed class Events : TestLoggerEvents
        {
#pragma warning disable CS0067 // vstest has more events than the logger uses
            public override event EventHandler<TestRunMessageEventArgs> TestRunMessage;
            public override event EventHandler<TestRunStartEventArgs> TestRunStart;
            public override event EventHandler<TestResultEventArgs> TestResult;
            public override event EventHandler<TestRunCompleteEventArgs> TestRunComplete;
            public override event EventHandler<DiscoveryStartEventArgs> DiscoveryStart;
            public override event EventHandler<TestRunMessageEventArgs> DiscoveryMessage;
            public override event EventHandler<DiscoveredTestsEventArgs> DiscoveredTests;
            public override event EventHandler<DiscoveryCompleteEventArgs> DiscoveryComplete;
#pragma warning restore CS0067

            public void Run(params TestResult[] results)
            {
                TestRunStart?.Invoke(this, new TestRunStartEventArgs(
                    new TestRunCriteria(new[] { typeof(OrangebeardLoggerTests).Assembly.Location }, 1)));
                foreach (var result in results)
                {
                    TestResult?.Invoke(this, new TestResultEventArgs(result));
                }

                TestRunComplete?.Invoke(this, new TestRunCompleteEventArgs(null, false, false, null, null, TimeSpan.Zero));
            }
        }

        private readonly Dictionary<string, string> _pipelineVariables = new Dictionary<string, string>();
        private FakeOrangebeard _orangebeard;

        [TestInitialize]
        public void StartServer()
        {
            // The pipeline that runs these tests has settings of its own, to report them
            foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            {
                var name = (string)variable.Key;
                if (!name.StartsWith("orangebeard", StringComparison.OrdinalIgnoreCase)) continue;
                _pipelineVariables[name] = (string)variable.Value;
                Environment.SetEnvironmentVariable(name, null);
            }

            _orangebeard = new FakeOrangebeard();
            Environment.SetEnvironmentVariable("orangebeard_endpoint", _orangebeard.Endpoint);
            Environment.SetEnvironmentVariable("orangebeard_accessToken", Guid.NewGuid().ToString());
            Environment.SetEnvironmentVariable("orangebeard_project", "unit-test");
            Environment.SetEnvironmentVariable("orangebeard_testset", "a test set");
        }

        [TestCleanup]
        public void StopServer()
        {
            _orangebeard.Dispose();
            foreach (var name in new[] { "endpoint", "accessToken", "project", "testset" })
            {
                Environment.SetEnvironmentVariable("orangebeard_" + name, null);
            }

            foreach (var variable in _pipelineVariables)
            {
                Environment.SetEnvironmentVariable(variable.Key, variable.Value);
            }
        }

        private static TestResult Result(string fullName, string displayName, TestOutcome outcome,
            string executor = "executor://NUnit3TestExecutor")
        {
            return new TestResult(new TestCase(fullName, new Uri(executor), "tests.dll") { DisplayName = displayName })
            {
                Outcome = outcome,
                StartTime = DateTimeOffset.UtcNow,
                Duration = TimeSpan.FromMilliseconds(5)
            };
        }

        private static void Report(params TestResult[] results)
        {
            var events = new Events();
            new OrangebeardLogger().Initialize(events, Path.GetTempPath());
            events.Run(results);
        }

        private TestStatus StatusOf(string testName)
        {
            var test = _orangebeard.To("test/start").Single(r => (string)r.Body["testName"] == testName);
            return _orangebeard.To("test/finish/" + test.Answer).Single().Body["status"].ToObject<TestStatus>();
        }

        [TestMethod]
        public void ARunIsStartedAndFinishedOnce()
        {
            Report(Result("My.Tests.Works", "Works", TestOutcome.Passed));

            var run = _orangebeard.To("test-run/start").Single();
            Assert.AreEqual("a test set", (string)run.Body["testSetName"]);
            Assert.IsTrue(run.Body["attributes"].Any(a => (string)a["key"] == "Target" && (string)a["value"] == "net48"), run.Text);
            Assert.HasCount(1, _orangebeard.To("test-run/finish/" + run.Answer));
        }

        [TestMethod]
        public void EveryOutcomeGetsItsOwnStatus()
        {
            Report(
                Result("My.Tests.Works", "Works", TestOutcome.Passed),
                Result("My.Tests.Fails", "Fails", TestOutcome.Failed),
                Result("My.Tests.Ignored", "Ignored", TestOutcome.Skipped));

            Assert.AreEqual(TestStatus.PASSED, StatusOf("Works"));
            Assert.AreEqual(TestStatus.FAILED, StatusOf("Fails"));
            Assert.AreEqual(TestStatus.SKIPPED, StatusOf("Ignored"));
        }

        [TestMethod]
        public void TestsOfOneClassShareASuite()
        {
            Report(
                Result("My.First.One", "One", TestOutcome.Passed),
                Result("My.Second.Two", "Two", TestOutcome.Passed),
                Result("My.First.Three", "Three", TestOutcome.Passed));

            var suites = _orangebeard.To("suite/start").Select(r => string.Join(".", r.Body["suiteNames"])).ToList();
            CollectionAssert.AreEquivalent(new[] { "My.First", "My.Second" }, suites);
            var suiteOf = _orangebeard.To("test/start").ToDictionary(r => (string)r.Body["testName"], r => (string)r.Body["suiteUUID"]);
            Assert.AreEqual(suiteOf["One"], suiteOf["Three"]);
            Assert.AreNotEqual(suiteOf["One"], suiteOf["Two"]);
        }

        [TestMethod]
        public void TheErrorIsLoggedWithTheFailedTest()
        {
            var failed = Result("My.Tests.Fails", "Fails", TestOutcome.Failed);
            failed.ErrorMessage = "expected 1 but was 2";
            failed.ErrorStackTrace = "at My.Tests.Fails()";
            Report(Result("My.Tests.Works", "Works", TestOutcome.Passed), failed);

            var log = _orangebeard.To("log").Single().Body;
            Assert.AreEqual(LogLevel.ERROR, log["logLevel"].ToObject<LogLevel>());
            Assert.AreEqual("expected 1 but was 2\nat My.Tests.Fails()", (string)log["message"]);
            var test = _orangebeard.To("test/start").Single(r => (string)r.Body["testName"] == "Fails");
            Assert.AreEqual(test.Answer, (string)log["testUUID"]);
        }

        [TestMethod]
        public void AnXunitTestIsReportedWithoutItsClassName()
        {
            Report(Result("My.Tests.Works", "My.Tests.Works(value: 1)", TestOutcome.Passed, "executor://xunit/VsTestRunner2/netcoreapp"));

            Assert.AreEqual(TestStatus.PASSED, StatusOf("Works(value: 1)"));
        }
    }
}
