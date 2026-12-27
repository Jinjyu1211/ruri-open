using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Ruri.Ui.Lumin;

/// <summary>
/// Disposable push/pop helpers. Every ImGui stack push in the Lumin components goes
/// through one of these so early returns and exceptions can never leave the style,
/// ID or disabled stacks unbalanced (an unbalanced stack crashes the game frame).
/// </summary>
public static class LuminScope
{
    /// <summary>Starts an empty style scope; chain <see cref="StyleScope.Color"/> / <see cref="StyleScope.Var(ImGuiStyleVar, float)"/>.</summary>
    public static StyleScope Style() => default;

    public static StyleScope Color(ImGuiCol col, Vector4 value) => default(StyleScope).Color(col, value);

    public static StyleScope Var(ImGuiStyleVar var, float value) => default(StyleScope).Var(var, value);

    public static StyleScope Var(ImGuiStyleVar var, Vector2 value) => default(StyleScope).Var(var, value);

    /// <summary>Always calls BeginDisabled(disabled) so the matching EndDisabled is unconditional.</summary>
    public static DisabledScope Disabled(bool disabled)
    {
        ImGui.BeginDisabled(disabled);
        return new DisabledScope(true);
    }

    public static IdScope Id(string id)
    {
        ImGui.PushID(id);
        return new IdScope(true);
    }

    public static IdScope Id(int id)
    {
        ImGui.PushID(id);
        return new IdScope(true);
    }

    public static FontScope Font(ImFontPtr font, bool push)
    {
        if (push)
            ImGui.PushFont(font);
        return new FontScope(push);
    }

    public static TextWrapScope TextWrap(float localWrapX = 0f)
    {
        ImGui.PushTextWrapPos(localWrapX);
        return new TextWrapScope(true);
    }

    public struct StyleScope : IDisposable
    {
        private int _colors;
        private int _vars;

        public StyleScope Color(ImGuiCol col, Vector4 value)
        {
            ImGui.PushStyleColor(col, value);
            _colors++;
            return this;
        }

        public StyleScope Var(ImGuiStyleVar var, float value)
        {
            ImGui.PushStyleVar(var, value);
            _vars++;
            return this;
        }

        public StyleScope Var(ImGuiStyleVar var, Vector2 value)
        {
            ImGui.PushStyleVar(var, value);
            _vars++;
            return this;
        }

        public void Dispose()
        {
            if (_vars > 0)
                ImGui.PopStyleVar(_vars);
            if (_colors > 0)
                ImGui.PopStyleColor(_colors);
            _vars = 0;
            _colors = 0;
        }
    }

    public readonly struct DisabledScope(bool active) : IDisposable
    {
        public void Dispose()
        {
            if (active)
                ImGui.EndDisabled();
        }
    }

    public readonly struct IdScope(bool active) : IDisposable
    {
        public void Dispose()
        {
            if (active)
                ImGui.PopID();
        }
    }

    public readonly struct FontScope(bool active) : IDisposable
    {
        public void Dispose()
        {
            if (active)
                ImGui.PopFont();
        }
    }

    public readonly struct TextWrapScope(bool active) : IDisposable
    {
        public void Dispose()
        {
            if (active)
                ImGui.PopTextWrapPos();
        }
    }
}
