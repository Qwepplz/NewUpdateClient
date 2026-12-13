using System;
using System.IO;

namespace UpdateClient.Config
{
    internal static class GitHubTokenConfig
    {
        private const string FileName = ".updateclient.env";
        private const string TokenPrefix = "GITHUB_TOKEN=";

        internal static string Load(string targetDirectoryPath)
        {
            try
            {
                string token = null;
                foreach (string line in File.ReadAllLines(Path.Combine(targetDirectoryPath, FileName)))
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    if (token != null || !line.StartsWith(TokenPrefix, StringComparison.Ordinal))
                    {
                        return InvalidConfiguration();
                    }

                    token = Normalize(line.Substring(TokenPrefix.Length));
                    if (token == null)
                    {
                        return InvalidConfiguration();
                    }
                }

                return token ?? InvalidConfiguration();
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Console.WriteLine("Unable to read GitHub token configuration. Using anonymous access.");
                return null;
            }
        }

        internal static void Save(string targetDirectoryPath, string token)
        {
            string normalized = Normalize(token);
            if (normalized == null)
            {
                throw new ArgumentException("Invalid GitHub token.", nameof(token));
            }

            File.WriteAllText(Path.Combine(targetDirectoryPath, FileName), TokenPrefix + normalized);
        }

        private static string Normalize(string value)
        {
            string token = value?.Trim();
            if (string.IsNullOrEmpty(token))
            {
                return null;
            }

            foreach (char character in token)
            {
                if (!char.IsAsciiLetterOrDigit(character) && character != '_')
                {
                    return null;
                }
            }

            return token;
        }

        private static string InvalidConfiguration()
        {
            Console.WriteLine("Invalid GitHub token configuration. Using anonymous access.");
            return null;
        }
    }
}
