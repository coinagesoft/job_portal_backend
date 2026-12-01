using System.Text.RegularExpressions;

namespace JobPortal.Services.AI;

/// <summary>
/// This portal is for blue-collar / skilled-trades jobs (maritime, offshore,
/// welding, fitting, supervision ...). AI sources (Affinda CV parsing and the
/// OpenAI job-description / skill suggestions) regularly return IT / software
/// skills ("Python (Programming Language)", "Bootstrap (Front-End Framework)",
/// "Software Development" ...). Those do not belong on a trades profile or a
/// trades job post, so every AI-generated skill list is passed through here.
///
/// Matching is whole-word and case-insensitive, so "Java" is blocked but
/// "Javascript" is covered by its own term. Trade skills such as
/// "API 510 Inspector", "AWS D1.1 Welding", "Rust Removal", "Colour Coding",
/// "PLC Programming", "AutoCAD", "SCADA" or "Engineering Analysis" are
/// deliberately NOT blocked.
///
/// To block more, add a term to <see cref="BlockedTerms"/>.
/// To allow something that is wrongly blocked, add it to <see cref="AllowList"/>.
/// </summary>
public static class BlueCollarSkillFilter
{
    // Whole-word terms. Matched as a complete word/phrase inside the skill text.
    private static readonly string[] BlockedTerms =
    {
        // languages
        "python", "java", "javascript", "typescript", "c++", "c#", "php", "ruby",
        "golang", "kotlin", "scala", "perl", "objective-c",
        "visual basic", "vb.net", "assembly language", "html", "html5", "css",
        "css3", "sass", "scss", "xml", "json", "yaml", "graphql", "sql", "t-sql",
        "pl/sql", "plsql", "nosql", "mysql", "postgresql", "postgres", "mongodb",
        "sqlite", "redis", "firebase", "oracle database", "sql server",

        // frameworks / libraries
        "react", "react.js", "reactjs", "react native", "angularjs", "angular.js",
        "vue", "vue.js", "vuejs", "node.js", "nodejs", "express.js", "expressjs",
        "next.js", "nextjs", "django", "spring boot", "springboot",
        "hibernate", "laravel", ".net", "asp.net", "dotnet", "jquery", "bootstrap",
        "tailwind", "tailwind css", "flutter", "xamarin", "numpy", "pandas",
        "tensorflow", "pytorch", "scikit-learn", "selenium", "junit",

        // dev / devops / cloud
        "devops", "docker", "kubernetes", "jenkins", "ci/cd", "terraform",
        "ansible", "git", "github", "gitlab", "bitbucket", "jira",
        "amazon web services", "aws cloud", "aws lambda", "aws ec2", "aws s3", "azure", "microsoft azure", "google cloud",
        "gcp", "cloud computing", "serverless", "microservices", "restful",
        "rest api", "rest apis", "web api", "web services",

        // general IT
        "software development", "software engineering", "software engineer",
        "software testing", "software architecture", "software design",
        "software development life cycle", "sdlc", "web development",
        "web design", "web application", "web applications", "mobile app",
        "mobile app development", "android development", "ios development",
        "front-end", "frontend", "front end", "back-end", "backend", "back end",
        "full stack", "full-stack", "fullstack", "object-oriented programming",
        "oop", "data structures", "algorithms", "computer programming",
        "programming language", "programming languages",
        "scripting", "shell scripting", "bash", "powershell",
        "database design", "database management", "database administration",
        "data science", "data scientist", "data engineering", "big data",
        "machine learning", "deep learning", "artificial intelligence",
        "natural language processing", "nlp", "computer vision",
        "data mining", "business intelligence", "power bi", "tableau",
        "etl", "data warehouse", "data warehousing",
        "cybersecurity", "cyber security", "information security",
        "penetration testing", "ethical hacking", "network security",
        "linux", "unix", "windows server", "virtualization", "vmware",
        "agile", "scrum", "devsecops", "ui/ux", "ux design",
        "ui design", "user interface design", "user experience",
        "wordpress", "shopify", "seo", "search engine optimization",
        "capability maturity model", "cmmi", "itil", "content repository"
    };

    // Lightcast / Affinda attach a category in brackets to many skills,
    // e.g. "Python (Programming Language)", "Bootstrap (Front-End Framework)".
    // Any skill carrying one of these categories is IT by definition.
    private static readonly Regex BlockedCategory = new(
        @"\((?:[^)]*\b)?(?:programming language|scripting language|markup language|query language|" +
        @"front-end framework|back-end framework|web framework|software framework|" +
        @"application framework|javascript library|software library|operating system|" +
        @"database|cloud platform|version control|web server)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Exact skills that must never be blocked even if a blocked word appears.
    private static readonly HashSet<string> AllowList =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // add trade skills here if they are ever wrongly removed
        };

    private static readonly Regex BlockedTermRegex = BuildTermRegex();

    private static Regex BuildTermRegex()
    {
        // (?<![A-Za-z0-9]) / (?![A-Za-z0-9]) = whole-word match that also works
        // for terms containing symbols such as "c++", "c#" and ".net".
        var alternation = string.Join("|",
            BlockedTerms
                .OrderByDescending(t => t.Length)
                .Select(Regex.Escape));

        return new Regex(
            $@"(?<![A-Za-z0-9])(?:{alternation})(?![A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            TimeSpan.FromSeconds(1));
    }

    /// <summary>True when the skill is an IT / software skill that should not be added.</summary>
    public static bool IsItSkill(string? skill)
    {
        if (string.IsNullOrWhiteSpace(skill))
            return false;

        var s = skill.Trim();

        if (AllowList.Contains(s))
            return false;

        try
        {
            return BlockedCategory.IsMatch(s) || BlockedTermRegex.IsMatch(s);
        }
        catch (RegexMatchTimeoutException)
        {
            return false; // never block on a regex problem
        }
    }

    /// <summary>Returns the list without IT / software skills (order kept, duplicates removed).</summary>
    public static List<string> RemoveItSkills(IEnumerable<string>? skills)
    {
        if (skills == null)
            return new List<string>();

        return skills
            .Where(s => !string.IsNullOrWhiteSpace(s) && !IsItSkill(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}