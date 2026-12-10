using System.Collections.Generic;

namespace Shaderpark.Scrabble
{
    /// <summary>
    /// Two-human real-time match orchestration (no AI). Mirrors <see cref="Game"/>'s
    /// rules but keeps both sides symmetric ("A"/"B") since either side's moves may
    /// arrive from a remote player over the network. Runs only on the authoritative
    /// (host) peer; the other peer renders synced state and its own private rack.
    /// </summary>
    public sealed class PvpGame
    {
        public readonly Board board = new Board();
        public readonly Bag bag;
        public readonly List<char> rackA = new List<char>();
        public readonly List<char> rackB = new List<char>();

        public int scoreA;
        public int scoreB;
        public bool turnA = true;
        public bool over;
        public string lastEvent = "";
        // How the game ended and what the leftover tiles were worth (null until over).
        public GameEnd end;

        private readonly Dict dict;
        private int scoreless;

        public PvpGame(Dict dict, long seed)
        {
            this.dict = dict;
            bag = new Bag(new System.Random((int)seed));
            bag.Fill(rackA, 7);
            bag.Fill(rackB, 7);
        }

        public int BagSize() { return bag.Size(); }

        public List<char> RackOf(bool isA) { return isA ? rackA : rackB; }

        public Board.Validation TrySubmit(bool isA, Move m)
        {
            Board.Validation v = board.ValidateHuman(m, dict);
            if (!v.ok) return v;
            board.Apply(m);
            List<char> rack = RackOf(isA);
            m.RemoveFromRack(rack);
            if (isA) scoreA += v.score; else scoreB += v.score;
            bag.Fill(rack, 7);
            scoreless = 0;
            // Moves arriving from the UI/network carry no word; recover it.
            if (m.word.Length == 0 && v.words.Count > 0) m.word = v.words[0];
            lastEvent = (isA ? "A" : "B") + " played " + m.word + " for " + v.score;
            if (m.TilesPlaced() == 7) lastEvent += " (bingo)";
            if (rack.Count == 0 && bag.IsEmpty()) FinishByGoingOut(isA);
            else turnA = !isA;
            return v;
        }

        public void Pass(bool isA)
        {
            scoreless++;
            lastEvent = (isA ? "A" : "B") + " passed";
            EndIfStalled();
            if (!over) turnA = !isA;
        }

        public bool Exchange(bool isA, int[] indices)
        {
            if (bag.Size() < Game.MinBagForExchange || indices.Length == 0) return false;
            List<char> rack = RackOf(isA);
            int[] idx = (int[])indices.Clone();
            System.Array.Sort(idx);
            List<char> removed = new List<char>();
            for (int i = idx.Length - 1; i >= 0; i--)
            {
                removed.Add(rack[idx[i]]);
                rack.RemoveAt(idx[i]);
            }
            bag.Fill(rack, 7);
            for (int i = 0; i < removed.Count; i++) bag.PutBack(removed[i]);
            scoreless++;
            lastEvent = (isA ? "A" : "B") + " exchanged " + removed.Count + " tile(s)";
            EndIfStalled();
            if (!over) turnA = !isA;
            return true;
        }

        private void EndIfStalled()
        {
            if (scoreless >= 6)
            {
                end = GameEnd.ForStall(rackA, rackB);
                scoreA -= ScrabbleData.RackValue(rackA);
                scoreB -= ScrabbleData.RackValue(rackB);
                over = true;
            }
        }

        private void FinishByGoingOut(bool wentOutIsA)
        {
            end = GameEnd.ForGoingOut(wentOutIsA ? 0 : 1, rackA, rackB);
            if (wentOutIsA)
            {
                scoreA += ScrabbleData.RackValue(rackB);
                scoreB -= ScrabbleData.RackValue(rackB);
            }
            else
            {
                scoreB += ScrabbleData.RackValue(rackA);
                scoreA -= ScrabbleData.RackValue(rackA);
            }
            over = true;
        }
    }
}
