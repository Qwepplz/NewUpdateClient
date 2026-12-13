using System;
using System.IO;
using System.Reflection;
using System.Text;
using UpdateClient.Config;

namespace UpdateClient.ConsoleUi
{
    internal sealed class StartupMenu
    {
        public bool ShowStartupPrompt(string targetDirectoryPath, out RepositoryTarget target, out string branch)
        {
            if (string.IsNullOrWhiteSpace(targetDirectoryPath)) throw new ArgumentException("Value cannot be empty.", nameof(targetDirectoryPath));

            target = null;
            branch = null;
            try
            {
                while (true)
                {
                    this.ShowRepositoryMenu(targetDirectoryPath);
                    ConsoleKeyInfo keyInfo = Console.ReadKey(true);
                    if (keyInfo.Key == ConsoleKey.D1 || keyInfo.Key == ConsoleKey.NumPad1 || keyInfo.Key == ConsoleKey.Enter)
                    {
                        string selectedBranch = this.ShowBetterbotBranchMenu();
                        if (selectedBranch != null)
                        {
                            target = AppOptions.Betterbot;
                            branch = selectedBranch;
                            return true;
                        }
                    }
                    else if (keyInfo.Key == ConsoleKey.D2 || keyInfo.Key == ConsoleKey.NumPad2)
                    {
                        target = AppOptions.Get5;
                        Console.WriteLine("Starting Get5 sync.");
                        Console.WriteLine();
                        return true;
                    }
                    else if (keyInfo.Key == ConsoleKey.D3 || keyInfo.Key == ConsoleKey.NumPad3)
                    {
                        try
                        {
                            this.ShowGitHubTokenPrompt(targetDirectoryPath);
                        }
                        catch (Exception ex) when (ex is IOException || ex is InvalidOperationException)
                        {
                            Console.WriteLine("GitHub token input is unavailable. Exiting.");
                            return false;
                        }
                    }
                    else if (keyInfo.Key == ConsoleKey.Escape)
                    {
                        Console.WriteLine("Exited by user.");
                        return false;
                    }
                }
            }
            catch
            {
                target = AppOptions.Betterbot;
                branch = StartSync("Betterbot stable", AppOptions.StableBranchName);
                return true;
            }
        }

        private void ShowRepositoryMenu(string targetDirectoryPath)
        {
            AssemblyInformationalVersionAttribute versionAttribute =
                typeof(StartupMenu).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            string version = versionAttribute == null
                ? typeof(StartupMenu).Assembly.GetName().Version.ToString(3)
                : versionAttribute.InformationalVersion;

            Console.WriteLine("UpdateClient updater v" + version);
            Console.WriteLine();
            Console.WriteLine("Target folder:");
            Console.WriteLine(targetDirectoryPath);
            Console.WriteLine();
            Console.WriteLine("Select repository:");
            Console.WriteLine("  1. Betterbot");
            Console.WriteLine("  2. Get5");
            Console.WriteLine("  3. Set GitHub Token");
            Console.WriteLine();
            Console.WriteLine("Press ENTER to select Betterbot.");
            Console.WriteLine("Press ESC to exit immediately.");
            Console.WriteLine();
        }

        private void ShowGitHubTokenPrompt(string targetDirectoryPath)
        {
            Console.Write("Enter GitHub token, or press ESC to cancel: ");
            var input = new StringBuilder();
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(true);
                switch (key.Key)
                {
                    case ConsoleKey.Escape:
                        Console.WriteLine();
                        return;
                    case ConsoleKey.Enter:
                        Console.WriteLine();
                        try
                        {
                            GitHubTokenConfig.Save(targetDirectoryPath, input.ToString());
                            Console.WriteLine("GitHub token saved successfully.");
                        }
                        catch (ArgumentException)
                        {
                            Console.WriteLine("GitHub token is empty or invalid.");
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            Console.WriteLine("Unable to save GitHub token.");
                        }
                        return;
                    case ConsoleKey.Backspace:
                        if (input.Length > 0)
                        {
                            input.Length--;
                        }
                        break;
                    default:
                        if (!char.IsControl(key.KeyChar))
                        {
                            input.Append(key.KeyChar);
                        }
                        break;
                }
            }
        }

        private string ShowBetterbotBranchMenu()
        {
            while (true)
            {
                Console.WriteLine("Betterbot sync channel");
                Console.WriteLine();
                Console.WriteLine("  1. Stable version (main)");
                Console.WriteLine("  2. Advanced options");
                Console.WriteLine();
                Console.WriteLine("Press ENTER to sync stable version.");
                Console.WriteLine("Press ESC to return to repository selection.");
                Console.WriteLine();

                ConsoleKeyInfo keyInfo = Console.ReadKey(true);
                if (keyInfo.Key == ConsoleKey.D1 || keyInfo.Key == ConsoleKey.NumPad1 || keyInfo.Key == ConsoleKey.Enter)
                {
                    return StartSync("Betterbot stable", AppOptions.StableBranchName);
                }

                if (keyInfo.Key == ConsoleKey.D2 || keyInfo.Key == ConsoleKey.NumPad2)
                {
                    string advancedBranch = this.ShowAdvancedMenu();
                    if (advancedBranch != null)
                    {
                        return advancedBranch;
                    }
                }

                if (keyInfo.Key == ConsoleKey.Escape)
                {
                    Console.WriteLine("Returning to repository selection...");
                    Console.WriteLine();
                    return null;
                }
            }
        }

        private string ShowAdvancedMenu()
        {
            Console.WriteLine("Advanced options");
            Console.WriteLine();
            Console.WriteLine("Select sync channel:");
            Console.WriteLine("  1. Development version (dev)");
            Console.WriteLine();
            Console.WriteLine("Press ESC to return to the Betterbot menu.");
            Console.WriteLine();

            while (true)
            {
                ConsoleKeyInfo keyInfo = Console.ReadKey(true);
                if (keyInfo.Key == ConsoleKey.D1 || keyInfo.Key == ConsoleKey.NumPad1)
                {
                    return StartSync("Betterbot development", AppOptions.DevelopmentBranchName);
                }

                if (keyInfo.Key == ConsoleKey.Escape)
                {
                    Console.WriteLine("Returning to Betterbot menu...");
                    Console.WriteLine();
                    return null;
                }
            }
        }

        private static string StartSync(string channelName, string branchName)
        {
            Console.WriteLine(string.Format("Starting {0} sync from branch: {1}", channelName, branchName));
            Console.WriteLine();
            return branchName;
        }

        public bool ShowMirrorConfirmation(RepositoryTarget target, string githubFailureMessage)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));

            Console.WriteLine("GitHub is unavailable for this sync.");
            if (!string.IsNullOrWhiteSpace(githubFailureMessage))
            {
                Console.WriteLine("GitHub error:");
                Console.WriteLine(githubFailureMessage);
            }

            Console.WriteLine();
            Console.WriteLine(string.Format("You can continue with the Gitee mirror for {0}.", target.DisplayName));
            Console.WriteLine("Risk: the mirror may lag behind GitHub.");
            Console.WriteLine("Continuing may sync an older version or miss newer files.");
            Console.WriteLine();
            Console.Write("Type YES to continue with the mirror, or press ENTER to cancel: ");
            try
            {
                string input = Console.ReadLine();
                Console.WriteLine();

                if (string.Equals((input ?? string.Empty).Trim(), "YES", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("Mirror sync confirmed.");
                    Console.WriteLine();
                    return true;
                }

                Console.WriteLine("Mirror sync canceled.");
                return false;
            }
            catch
            {
                Console.WriteLine();
                return false;
            }
        }

        public void PauseBeforeExit()
        {
            try
            {
                if (Environment.UserInteractive && !Console.IsInputRedirected && !Console.IsOutputRedirected)
                {
                    Console.WriteLine();
                    Console.Write("Press any key to continue . . .");
                    Console.ReadKey(true);
                    Console.WriteLine();
                }
            }
            catch
            {
            }
        }
    }
}
