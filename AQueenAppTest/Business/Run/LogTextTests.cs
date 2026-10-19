using AQueen.App.Business.Run;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // AB#809: a caller-supplied workingDir is logged; a CR/LF in it must not be able
    // to forge a second log line.
    [TestClass]
    public class LogTextTests
    {
        [TestMethod]
        [DataRow("C:\\work\r\ninfo: Run 01H finished: Success")]
        [DataRow("C:\\work\ninfo: forged")]
        [DataRow("C:\\work\u0000\u001b[31m\u0085\u2028\u2029\t")]
        public void Escape_PathWithControlChars_LeavesNoControlChars(string path)
        {
            // Retrieve
            var input = path;

            // Capture
            var escaped = LogText.Escape(input);

            // Assert
            Assert.IsFalse(
                escaped.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'),
                $"escaped text still contains a control char: {escaped}");
            StringAssert.StartsWith(escaped, "C:\\work");
        }

        [TestMethod]
        public void Escape_NewLine_IsVisibleAsBackslashN()
        {
            // Retrieve
            var input = "a\r\nb";

            // Capture
            var escaped = LogText.Escape(input);

            // Assert
            Assert.AreEqual("a\\r\\nb", escaped);
        }

        [TestMethod]
        public void Escape_PlainPath_IsUnchanged()
        {
            // Retrieve
            var input = @"D:\Git\Some Repo\src";

            // Capture
            var escaped = LogText.Escape(input);

            // Assert
            Assert.AreSame(input, escaped);
        }
    }
}
