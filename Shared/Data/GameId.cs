using System.Xml.Serialization;

namespace Shared.Data
{
    [XmlRoot("GameId")]
    public struct GameId
    {
        [XmlElement("Name")]
        public string Name;

        [XmlElement("Path")]
        public string Path;

        /// <summary>
        /// Path to the cached game icon (extracted from exe).
        /// Set by the helper after icon extraction.
        /// </summary>
        [XmlElement("IconPath")]
        public string IconPath;

        public GameId(string name, string path)
        {
            Name = name;
            Path = path;
            IconPath = null;
        }

        public GameId(string name, string path, string iconPath)
        {
            Name = name;
            Path = path;
            IconPath = iconPath;
        }

        public bool IsValid()
        {
            return !string.IsNullOrEmpty(Name);
        }

        public static bool operator ==(GameId g1, GameId g2)
        {
            return string.Equals(g1.Name, g2.Name, System.StringComparison.Ordinal)
                && string.Equals(g1.Path, g2.Path, System.StringComparison.Ordinal);
        }

        public static bool operator !=(GameId p1, GameId p2)
        {
            return !(p1 == p2);
        }

        public override bool Equals(object obj)
        {
            if (obj is GameId other)
            {
                return this == other;
            }
            return false;
        }

        public override int GetHashCode()
        {
            if (string.IsNullOrEmpty(Name) ||string.IsNullOrEmpty(Path))
            {
                return -1;
            }

            return Name.GetHashCode() ^ Path.GetHashCode();
        }

        public override string ToString()
        {
            if (string.IsNullOrEmpty(Name))
                return "Nothing";
            return $"{Name} at {Path}";
        }
    }
}
