using System;
using System.IO;
using UnityEngine;

namespace UndoLastAction
{
    internal static class StatusLogger
    {
        internal static void Write(string message)
        {
            try
            {
                string directory = Path.Combine(Application.persistentDataPath, "Logs");
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "UndoLastAction.status.log"),
                    DateTime.Now.ToString("O") + " " + message + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
