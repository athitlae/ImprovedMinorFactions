<?xml version="1.0" encoding="utf-8"?>
<xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
    <xsl:output omit-xml-declaration="yes"/>

    <xsl:template match="@*|node()">
        <xsl:copy>
            <xsl:apply-templates select="@*|node()"/>
        </xsl:copy>
    </xsl:template>

    <!-- nord, vakken and darshi ship without notable templates, so their camps can't make notables.
         borrow the neighbour's like the old spcultures.xslt did. Skipped if another mod already added some. -->
    <xsl:template match="Culture[@id='nord' or @id='vakken'][not(notable_templates)]">
        <xsl:copy>
            <xsl:apply-templates select="@*|node()"/>
            <xsl:copy-of select="../Culture[@id='sturgia']/notable_templates"/>
        </xsl:copy>
    </xsl:template>

    <xsl:template match="Culture[@id='darshi'][not(notable_templates)]">
        <xsl:copy>
            <xsl:apply-templates select="@*|node()"/>
            <xsl:copy-of select="../Culture[@id='aserai']/notable_templates"/>
        </xsl:copy>
    </xsl:template>
</xsl:stylesheet>
