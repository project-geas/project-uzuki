// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using Wol.Engine.Imaging;
using Wol.Engine.UI;

namespace Wol.Games.Saga3.Runtime;

/// <summary>Portable Episode III Skill Line (Line A / Line B) progression session over <see cref="IUIOverlay"/>.</summary>
public sealed class SkillLineSession
{
    private static readonly Rgba32 Backdrop = new(14, 14, 34, 190);

    private readonly IUIOverlay? _overlay;
    private GameState? _state;
    private int _memberIndex;
    private bool _open;
    private string _status = "";

    public bool IsOpen => _open;
    public event Action? Closed;

    public SkillLineSession(IUIOverlay? overlay = null)
    {
        _overlay = overlay;
        if (_overlay != null) _overlay.ActionPressed += OnAction;
    }

    public void Open(GameState state, int memberIndex = 0)
    {
        _state = state;
        _memberIndex = Math.Clamp(memberIndex, 0, Math.Max(0, state.Party.Count - 1));
        _open = true;
        _status = "Spend Skill Points (SP) to unlock Line A / Line B skills.";
        Refresh();
    }

    public void Close()
    {
        _open = false;
        _overlay?.Hide();
        Closed?.Invoke();
    }

    public void Execute(string actionId) => OnAction(actionId);

    private void OnAction(string actionId)
    {
        if (!_open || _state == null) return;
        if (actionId == "next_char")
        {
            _memberIndex = (_memberIndex + 1) % _state.Party.Count;
            _status = $"Viewing {_state.Party[_memberIndex].Name}'s Skill Line.";
            Refresh();
            return;
        }
        if (actionId == "close")
        {
            Close();
            return;
        }
        if (actionId.StartsWith("unlock_", StringComparison.Ordinal))
        {
            string skillId = actionId["unlock_".Length..];
            if (_state.UnlockSkill(_memberIndex, skillId))
                _status = $"Unlocked {skillId} on {_state.Party[_memberIndex].Name}!";
            else
                _status = "Already unlocked or insufficient SP.";
            Refresh();
        }
    }

    private void Refresh()
    {
        if (_overlay == null || !_open || _state == null) return;
        var member = _state.Party[_memberIndex];
        string learned = member.UnlockedSkills.Count > 0 ? string.Join(", ", member.UnlockedSkills) : "(none)";
        string body =
            $"{member.Name} — Lv.{member.Level}  •  SP: {member.SkillPoints}\n"
            + $"ATK {member.EffectiveAttack}  DEF {member.EffectiveDefense}  HP {member.Hp}/{member.EffectiveMaxHp}  EP {member.Ep}/{member.EffectiveMaxEp}\n"
            + $"Learned: {learned}";

        var buttons = new List<UIPanelButton>();
        foreach (var node in GameState.SkillCatalog)
        {
            bool owned = member.UnlockedSkills.Contains(node.Id);
            string tag = node.Branch == SkillBranch.LineA ? "[A]" : "[B]";
            buttons.Add(new UIPanelButton($"unlock_{node.Id}", $"{tag} {node.Name} ({node.CostSp} SP)", owned || member.SkillPoints < node.CostSp));
        }
        buttons.Add(new UIPanelButton("next_char", "Next Character"));
        buttons.Add(new UIPanelButton("close", "Back", false, true));

        _overlay.Present(new UIPanelDocument($"Skill Line — {member.Name}", body, _status, buttons.ToArray(), Backdrop, 640f));
    }
}
