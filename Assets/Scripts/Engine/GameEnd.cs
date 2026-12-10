using System.Collections.Generic;
using System.Text;

namespace Shaderpark.Scrabble
{
    /// <summary>
    /// How a finished game ended and what the tiles left on the racks were worth,
    /// so the UI can show those points before the final result. Sides are 0 and 1:
    /// in <see cref="Game"/> 0 = the human and 1 = the AI; in <see cref="PvpGame"/>
    /// 0 = A (host) and 1 = B (guest).
    /// </summary>
    public sealed class GameEnd
    {
        /// <summary>A player played their last tile with the bag empty.</summary>
        public const int WentOut = 1;
        /// <summary>Six scoreless turns in a row (passes/exchanges).</summary>
        public const int Stalled = 2;

        public int reason;
        /// <summary>The side that went out (WentOut only), else -1.</summary>
        public int outSide = -1;
        /// <summary>Each side's unplayed tiles at the end ('?' = blank).</summary>
        public readonly string[] left = { "", "" };
        /// <summary>Points each side gained (+) or lost (−) from the leftover tiles.</summary>
        public readonly int[] adjust = new int[2];

        /// <summary>Going out: the other side's leftover points move to the side that went out.</summary>
        public static GameEnd ForGoingOut(int outSide, List<char> rack0, List<char> rack1)
        {
            GameEnd e = new GameEnd();
            e.reason = WentOut;
            e.outSide = outSide;
            e.left[0] = new string(rack0.ToArray());
            e.left[1] = new string(rack1.ToArray());
            int stuck = ScrabbleData.RackValue(outSide == 0 ? rack1 : rack0);
            e.adjust[outSide] = stuck;
            e.adjust[1 - outSide] = -stuck;
            return e;
        }

        /// <summary>Stalled: each side loses the points left on its own rack.</summary>
        public static GameEnd ForStall(List<char> rack0, List<char> rack1)
        {
            GameEnd e = new GameEnd();
            e.reason = Stalled;
            e.left[0] = new string(rack0.ToArray());
            e.left[1] = new string(rack1.ToArray());
            e.adjust[0] = -ScrabbleData.RackValue(rack0);
            e.adjust[1] = -ScrabbleData.RackValue(rack1);
            return e;
        }

        /// <summary>Compact one-line form for syncing over the network ("" = none).</summary>
        public string Pack()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(reason).Append('|').Append(outSide).Append('|')
              .Append(left[0]).Append('|').Append(left[1]).Append('|')
              .Append(adjust[0]).Append('|').Append(adjust[1]);
            return sb.ToString();
        }

        /// <summary>Inverse of <see cref="Pack"/>; null for empty or malformed input.</summary>
        public static GameEnd Unpack(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            string[] f = s.Split('|');
            if (f.Length != 6) return null;
            GameEnd e = new GameEnd();
            if (!int.TryParse(f[0], out e.reason) || !int.TryParse(f[1], out e.outSide)) return null;
            e.left[0] = f[2];
            e.left[1] = f[3];
            if (!int.TryParse(f[4], out e.adjust[0]) || !int.TryParse(f[5], out e.adjust[1])) return null;
            return e;
        }
    }
}
