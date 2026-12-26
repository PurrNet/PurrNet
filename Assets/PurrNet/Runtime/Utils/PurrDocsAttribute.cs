using System;
using UnityEngine;
using UnityEditor;
#if UNITY_EDITOR
using UnityEditor.UIElements;
using UnityEngine.UIElements;
#endif

namespace PurrNet.Utils
{
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Class | AttributeTargets.Property)]
    public class PurrDocsAttribute : PropertyAttribute
    {
        public readonly string url;

        public PurrDocsAttribute(string docsExtension)
        {
            url = docsExtension;
        }
    }

#if UNITY_EDITOR
    [CustomPropertyDrawer(typeof(PurrDocsAttribute))]
    public class PurrDocsDrawer : PropertyDrawer
    {
        private const float IconWidth = 20f;
        private static GUIContent iconContent;

#if !UNITY_7000_0_OR_NEWER || PURRNET_UITK_CONTROLS
        public override VisualElement CreatePropertyGUI(SerializedProperty property)
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            var button = new Button(() =>
            {
                if (attribute is PurrDocsAttribute helpLink)
                    Application.OpenURL("https://purrnet.dev/docs/" + helpLink.url);
            }) { text = "?", tooltip = "Open documentation" };
            button.style.width = IconWidth;
            row.Add(button);
            var field = new PropertyField(property);
            field.style.flexGrow = 1;
            field.BindProperty(property.serializedObject);
            row.Add(field);
            return row;
        }
#endif

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            iconContent ??= EditorGUIUtility.IconContent("_Help");

            var iconRect = new Rect(position.x, position.y, IconWidth, EditorGUIUtility.singleLineHeight);
            var propertyRect = new Rect(position.x + IconWidth, position.y, position.width - IconWidth,
                position.height);

            if (GUI.Button(iconRect, iconContent, GUIStyle.none))
            {
                if (attribute is PurrDocsAttribute helpLink)
                    Application.OpenURL("https://purrnet.dev/docs/" + helpLink.url);
            }

            EditorGUI.PropertyField(propertyRect, property, label);
        }

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
        {
            return EditorGUI.GetPropertyHeight(property, label, true);
        }
    }
#endif
}
