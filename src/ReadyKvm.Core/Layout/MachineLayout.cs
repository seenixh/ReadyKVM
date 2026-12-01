using ReadyKvm.Core.Geometry;

namespace ReadyKvm.Core.Layout;

/// <summary>Serializable form of a <see cref="MachineLayout"/>; shared between machines.</summary>
public sealed class LayoutState
{
    public int Rows { get; set; } = 1;

    public int Columns { get; set; } = 2;

    /// <summary>Row-major cell contents. <see cref="Guid.Empty"/> marks an empty cell.</summary>
    public List<Guid> Cells { get; set; } = new();

    public bool WrapAround { get; set; }

    /// <summary>Monotonic version (UTC ticks of the last edit). Highest version wins when machines sync.</summary>
    public long Version { get; set; }
}

/// <summary>
/// A grid describing where each PC sits relative to the others. Moving the pointer off an edge
/// of one PC's desktop lands it on the neighbouring PC in that direction.
/// </summary>
public sealed class MachineLayout
{
    public const int MaxRows = 3;
    public const int MaxColumns = 4;

    private Guid[] _cells;

    public MachineLayout(int rows = 1, int columns = 2)
    {
        Rows = Math.Clamp(rows, 1, MaxRows);
        Columns = Math.Clamp(columns, 1, MaxColumns);
        _cells = new Guid[Rows * Columns];
    }

    public int Rows { get; private set; }

    public int Columns { get; private set; }

    public bool WrapAround { get; set; }

    public long Version { get; set; }

    public Guid this[int row, int column] => _cells[(row * Columns) + column];

    /// <summary>Machines in reading order (row by row, left to right).</summary>
    public IEnumerable<Guid> Machines => _cells.Where(c => c != Guid.Empty);

    public bool Contains(Guid id) => id != Guid.Empty && Array.IndexOf(_cells, id) >= 0;

    public (int Row, int Column)? Find(Guid id)
    {
        var index = Array.IndexOf(_cells, id);
        return index < 0 || id == Guid.Empty ? null : (index / Columns, index % Columns);
    }

    /// <summary>Places a machine in a cell. If the cell is occupied the two machines swap places.</summary>
    public void Place(Guid id, int row, int column)
    {
        if (id == Guid.Empty || row < 0 || row >= Rows || column < 0 || column >= Columns)
        {
            return;
        }

        var target = (row * Columns) + column;
        var current = Array.IndexOf(_cells, id);
        var displaced = _cells[target];

        _cells[target] = id;
        if (current >= 0 && current != target)
        {
            _cells[current] = displaced;
        }
        else if (current < 0 && displaced != Guid.Empty && displaced != id)
        {
            _cells[target] = id;
            AddToFirstFree(displaced);
        }
    }

    /// <summary>Adds a machine to the first empty cell, growing the grid if needed. Returns false if already present or full.</summary>
    public bool AddToFirstFree(Guid id)
    {
        if (id == Guid.Empty || Contains(id))
        {
            return false;
        }

        var free = Array.IndexOf(_cells, Guid.Empty);
        if (free < 0)
        {
            if (Columns < MaxColumns)
            {
                Resize(Rows, Columns + 1);
            }
            else if (Rows < MaxRows)
            {
                Resize(Rows + 1, Columns);
            }
            else
            {
                return false;
            }

            free = Array.IndexOf(_cells, Guid.Empty);
        }

        _cells[free] = id;
        return true;
    }

    public void Remove(Guid id)
    {
        var index = Array.IndexOf(_cells, id);
        if (index >= 0 && id != Guid.Empty)
        {
            _cells[index] = Guid.Empty;
        }
    }

    /// <summary>Changes the grid size, keeping machines in place where possible.</summary>
    public void Resize(int rows, int columns)
    {
        rows = Math.Clamp(rows, 1, MaxRows);
        columns = Math.Clamp(columns, 1, MaxColumns);
        if (rows == Rows && columns == Columns)
        {
            return;
        }

        var old = _cells;
        int oldRows = Rows, oldColumns = Columns;
        Rows = rows;
        Columns = columns;
        _cells = new Guid[rows * columns];

        var overflow = new List<Guid>();
        for (var r = 0; r < oldRows; r++)
        {
            for (var c = 0; c < oldColumns; c++)
            {
                var id = old[(r * oldColumns) + c];
                if (id == Guid.Empty)
                {
                    continue;
                }

                if (r < rows && c < columns)
                {
                    _cells[(r * columns) + c] = id;
                }
                else
                {
                    overflow.Add(id);
                }
            }
        }

        foreach (var id in overflow)
        {
            var free = Array.IndexOf(_cells, Guid.Empty);
            if (free >= 0)
            {
                _cells[free] = id;
            }
        }
    }

    /// <summary>
    /// Finds the next machine in the direction of <paramref name="edge"/>. Empty cells and machines that
    /// are not available (offline or paused) are skipped. Wraps around the grid if enabled.
    /// </summary>
    public Guid? Neighbor(Guid id, Edge edge, Func<Guid, bool>? isAvailable = null)
    {
        if (Find(id) is not (int row, int column))
        {
            return null;
        }

        var (dr, dc) = edge switch
        {
            Edge.Left => (0, -1),
            Edge.Right => (0, 1),
            Edge.Top => (-1, 0),
            _ => (1, 0),
        };

        int r = row, c = column;
        var steps = Math.Max(Rows, Columns);
        for (var i = 0; i < steps; i++)
        {
            r += dr;
            c += dc;
            if (r < 0 || r >= Rows || c < 0 || c >= Columns)
            {
                if (!WrapAround)
                {
                    return null;
                }

                r = (r + Rows) % Rows;
                c = (c + Columns) % Columns;
            }

            if (r == row && c == column)
            {
                return null;
            }

            var candidate = this[r, c];
            if (candidate != Guid.Empty && (isAvailable is null || isAvailable(candidate)))
            {
                return candidate;
            }
        }

        return null;
    }

    public MachineLayout Clone() => FromState(ToState());

    public LayoutState ToState() => new()
    {
        Rows = Rows,
        Columns = Columns,
        Cells = _cells.ToList(),
        WrapAround = WrapAround,
        Version = Version,
    };

    public static MachineLayout FromState(LayoutState? state)
    {
        if (state is null)
        {
            return new MachineLayout();
        }

        var layout = new MachineLayout(state.Rows, state.Columns)
        {
            WrapAround = state.WrapAround,
            Version = state.Version,
        };

        var seen = new HashSet<Guid>();
        for (var i = 0; i < layout._cells.Length && i < state.Cells.Count; i++)
        {
            var id = state.Cells[i];
            if (id != Guid.Empty && seen.Add(id))
            {
                layout._cells[i] = id;
            }
        }

        return layout;
    }
}
