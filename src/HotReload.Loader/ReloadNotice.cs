// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using UnityEngine;

namespace HotReload
{
    /// <summary>
    /// A line of text at the top of the screen for a few seconds. Drawn with IMGUI, not the game's UI page, so it shows
    /// even while that page is reloading or broken. Disabled, and so free, while there is nothing to show.
    /// </summary>
    public sealed class ReloadNotice : MonoBehaviour
    {
        const float kSeconds = 3f;
        const float kFadeSeconds = 0.5f;

        string m_Text;
        float m_Until;
        GUIStyle m_Style;

        void Awake() => enabled = false;

        public void Show(string text)
        {
            m_Text = text;
            m_Until = Time.unscaledTime + kSeconds;
            enabled = true;
        }

        void Update()
        {
            if (Time.unscaledTime >= m_Until)
                enabled = false;
        }

        void OnGUI()
        {
            if (Event.current.type != EventType.Repaint)
                return;
            if (m_Style == null)
                m_Style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, wordWrap = false };
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            m_Style.fontSize = Mathf.RoundToInt(16f * scale);
            var content = new GUIContent(m_Text);
            Vector2 size = m_Style.CalcSize(content) + new Vector2(32f, 14f) * scale;
            var box = new Rect((Screen.width - size.x) / 2f, 60f * scale, size.x, size.y);

            Color before = GUI.color;
            float alpha = Mathf.Clamp01((m_Until - Time.unscaledTime) / kFadeSeconds);
            GUI.color = new Color(0.05f, 0.09f, 0.14f, 0.85f * alpha);
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            GUI.color = new Color(1f, 1f, 1f, alpha);
            m_Style.Draw(box, content, false, false, false, false);
            GUI.color = before;
        }
    }
}
