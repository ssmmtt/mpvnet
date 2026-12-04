
using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

using Microsoft.CSharp;

using static mpvnet.Global;

namespace mpvnet
{
    class CSharpScriptHost
    {
        static readonly object Sync = new object();
        static readonly List<object> References = new List<object>();

        public static void ExecuteScriptsInFolder(string folder)
        {
            if (Directory.Exists(folder))
                foreach (string file in Directory.GetFiles(folder, "*.cs"))
                    App.RunTask(() => Execute(file));
        }

        static void Execute(string file)
        {
            string code = File.ReadAllText(file);
            string cacheDir = Path.Combine(Core.ConfigFolder, "scripts-cs-cache");
            if (!Directory.Exists(cacheDir))
                Directory.CreateDirectory(cacheDir);

            string filename = Path.GetFileNameWithoutExtension(file) + " " + StringHelp.GetMD5Hash(code) + "-v6.dll";
            string outputFile = Path.Combine(cacheDir, filename);

            if (!File.Exists(outputFile))
                Compile(outputFile, file);

            if (File.Exists(outputFile))
            {
                object instance = Assembly.LoadFile(outputFile).CreateInstance("Script");

                if (instance != null)
                {
                    lock (Sync)
                        References.Add(instance);
                }
                else
                    Terminal.WriteError("Failed to initialize script.", outputFile.FileName());
            }
        }

        public static void Compile(string outputFile, string file)
        {
            string tempOutput = outputFile + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                using (CSharpCodeProvider provider = new CSharpCodeProvider())
                {
                    CompilerParameters parameters = new CompilerParameters();

                    string[] dependencies = {
                        Application.ExecutablePath,
                        "Microsoft.VisualBasic.dll",
                        "System.Core.dll", "System.Data.dll", "System.dll", "System.Drawing.dll", "System.Web.dll",
                        "System.Windows.Forms.dll", "System.Xaml.dll", "System.Xml.dll", "System.Xml.Linq.dll",
                        "WPF\\PresentationCore.dll", "WPF\\PresentationFramework.dll", "WPF\\WindowsBase.dll"
                    };

                    foreach (string i in dependencies)
                        parameters.ReferencedAssemblies.Add(i);

                    parameters.OutputAssembly = tempOutput;
                    CompilerResults results = provider.CompileAssemblyFromFile(parameters, file);

                    var errors = results.Errors.Cast<CompilerError>()
                        .Where(i => !i.IsWarning)
                        .Select(i => "Line Number " + i.Line + "\nError Number: " + i.ErrorNumber + "\n" + i.ErrorText)
                        .ToArray();

                    if (errors.Length > 0)
                    {
                        Terminal.WriteError(string.Join(BR2, errors), Path.GetFileName(file));
                        FileHelp.Delete(tempOutput);
                        return;
                    }
                }

                if (File.Exists(tempOutput) && !File.Exists(outputFile))
                {
                    try { File.Move(tempOutput, outputFile); }
                    catch (IOException) { FileHelp.Delete(tempOutput); }
                }
                else
                    FileHelp.Delete(tempOutput);
            }
            catch
            {
                FileHelp.Delete(tempOutput);
                throw;
            }
        }
    }
}
